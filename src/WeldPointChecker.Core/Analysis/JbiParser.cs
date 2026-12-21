using System.Text;
using System.Text.RegularExpressions;

namespace WeldPointChecker.Core.Analysis;

public sealed record JbiCallSite(string JobName, IReadOnlyList<CaseDecision> Decisions, int LineNumber);

public sealed record ParsedJbi(string FileName, int SpotCount, IReadOnlyList<JbiCallSite> Calls);

/// <summary>
/// Yaskawa INFORM (JBI) reader. The rules intentionally follow the upstream project:
/// active CALL targets are followed, lines beginning with a configured comment/disable
/// prefix are ignored, and each active configured count instruction contributes one point.
/// </summary>
public static class JbiParser
{
    static JbiParser()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static string ReadText(string filePath)
    {
        byte[] bytes = File.ReadAllBytes(filePath);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return new UTF8Encoding(false, true).GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            // Yaskawa controllers commonly store JBI files in the simplified-Chinese GBK code page.
            return Encoding.GetEncoding(936).GetString(bytes);
        }
    }

    public static ParsedJbi Parse(string filePath, StaticAnalysisRules? rules = null)
    {
        StaticAnalysisRules activeRules = (rules ?? StaticAnalysisRules.Default).CloneNormalized();
        var callRegex = new Regex(
            $@"(?<![A-Za-z0-9_]){Regex.Escape(activeRules.CallKeyword)}(?![A-Za-z0-9_])\s+(?:JOB:)?(?:""([^""]+)""|'([^']+)'|([^\s]+))",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        Regex switchRegex = StaticAnalysisRules.KeywordRegex(
            activeRules.SwitchKeyword,
            $@"\s+(\S+)(?:\s+{Regex.Escape(activeRules.CaseKeyword)}\s+(\S+))?");
        Regex caseRegex = StaticAnalysisRules.KeywordRegex(activeRules.CaseKeyword, @"\s+(\S+)");
        Regex defaultRegex = StaticAnalysisRules.KeywordRegex(activeRules.DefaultKeyword, "");
        Regex endSwitchRegex = StaticAnalysisRules.KeywordRegex(activeRules.EndSwitchKeyword, "");

        string text = ReadText(filePath);
        string fileName = Path.GetFileName(filePath);
        int spotCount = 0;
        var calls = new List<JbiCallSite>();
        var frames = new List<SwitchFrame>();

        using var reader = new StringReader(text);
        string? raw;
        int lineNumber = 0;
        while ((raw = reader.ReadLine()) is not null)
        {
            lineNumber++;
            string line = raw.Trim().TrimStart('\uFEFF');
            if (line.Length == 0) continue;
            if (activeRules.IsCommentLine(line)) continue;

            if (activeRules.CountInstructions.Any(instruction =>
                    StaticAnalysisRules.StartsWithInstruction(line, instruction)))
                spotCount++;

            Match sw = switchRegex.Match(line);
            if (sw.Success)
            {
                string? inlineCase = sw.Groups[2].Success ? sw.Groups[2].Value : null;
                frames.Add(new SwitchFrame(sw.Groups[1].Value, inlineCase));
                continue;
            }

            Match ca = caseRegex.Match(line);
            if (ca.Success)
            {
                if (frames.Count > 0) frames[^1].CaseValue = ca.Groups[1].Value;
                continue;
            }

            if (defaultRegex.IsMatch(line))
            {
                if (frames.Count > 0) frames[^1].CaseValue = null;
                continue;
            }
            if (endSwitchRegex.IsMatch(line))
            {
                if (frames.Count > 0) frames.RemoveAt(frames.Count - 1);
                continue;
            }

            Match call = callRegex.Match(line);
            if (!call.Success) continue;

            string? jobName = null;
            for (int g = 1; g <= 3; g++)
            {
                if (call.Groups[g].Success) { jobName = call.Groups[g].Value; break; }
            }
            if (string.IsNullOrWhiteSpace(jobName)) continue;
            jobName = jobName.Trim();
            if (!jobName.EndsWith(".JBI", StringComparison.OrdinalIgnoreCase)) jobName += ".JBI";

            CaseDecision[] decisions = frames
                .Where(f => f.CaseValue is not null)
                .Select(f => new CaseDecision(f.Variable, f.CaseValue!))
                .ToArray();
            calls.Add(new JbiCallSite(jobName, decisions, lineNumber));
        }

        return new ParsedJbi(fileName, spotCount, calls);
    }

    private sealed class SwitchFrame(string variable, string? caseValue)
    {
        public string Variable { get; } = variable;
        public string? CaseValue { get; set; } = caseValue;
    }
}
