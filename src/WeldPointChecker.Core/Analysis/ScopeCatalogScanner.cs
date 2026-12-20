using System.Text.RegularExpressions;
using WeldPointChecker.Core.Text;

namespace WeldPointChecker.Core.Analysis;

/// <summary>
/// Discovers main-model choices from the Yaskawa MAIN.JBI framework without deciding which
/// ones the site wants: top-level SWITCH I001 branches that call a Pxx wrapper are catalogued,
/// even when the CALL is COMM-disabled. The engineer chooses the on/off switches in the UI.
/// </summary>
internal static class ScopeCatalogScanner
{
    private static readonly Regex CallRegex = new(
        @"\bCALL\s+(?:JOB:)?(?:""([^""]+)""|'([^']+)'|([^\s]+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SwitchRegex = new(
        @"^SWITCH\s+(\S+)(?:\s+CASE\s+(\S+))?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex CaseRegex = new(
        @"^CASE\s+(\S+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex DisabledPrefix = new(
        @"^COMM(?:\s|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex WrapperRegex = new(
        @"^P\d+[_\-\s]+(.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static IReadOnlyList<ScopeModelCandidate> Discover(IReadOnlyList<RobotRoot> roots)
    {
        var namesByCase = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        foreach (RobotRoot root in roots)
        {
            string mainPath = Path.Combine(root.RootPath, "MAIN.JBI");
            if (!File.Exists(mainPath)) continue;
            string text;
            try { text = JbiParser.ReadText(mainPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException)
            { continue; }

            foreach ((string mainCase, string job) in TopLevelWrapperCalls(text))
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

    private static IEnumerable<(string MainCase, string Job)> TopLevelWrapperCalls(string text)
    {
        var frames = new List<SwitchFrame>();
        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim().TrimStart('\uFEFF');
            if (line.Length == 0 || line[0] == '\'') continue;
            // Disabled calls still reveal which main-model/config branches exist in the
            // framework; they are catalog choices only and never counted as active work.
            if (DisabledPrefix.IsMatch(line)) line = line[4..].TrimStart();
            if (line.Length == 0) continue;

            Match sw = SwitchRegex.Match(line);
            if (sw.Success)
            {
                frames.Add(new SwitchFrame(sw.Groups[1].Value, sw.Groups[2].Success ? sw.Groups[2].Value : null));
                continue;
            }
            Match ca = CaseRegex.Match(line);
            if (ca.Success)
            {
                if (frames.Count > 0) frames[^1].Case = ca.Groups[1].Value;
                continue;
            }
            if (line.StartsWith("ENDSWITCH", StringComparison.OrdinalIgnoreCase))
            {
                if (frames.Count > 0) frames.RemoveAt(frames.Count - 1);
                continue;
            }
            if (line.StartsWith("DEFAULT", StringComparison.OrdinalIgnoreCase))
            {
                if (frames.Count > 0) frames[^1].Case = null;
                continue;
            }
            if (frames.Count != 1 ||
                !frames[0].Variable.Equals("I001", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(frames[0].Case))
                continue;
            Match call = CallRegex.Match(line);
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
