using System.Text;
using System.Text.RegularExpressions;

namespace WeldPointChecker.Core.Analysis;

public sealed record JbiCallSite(string JobName, IReadOnlyList<CaseDecision> Decisions, int LineNumber);

public sealed record ParsedJbi(string FileName, int SpotCount, IReadOnlyList<JbiCallSite> Calls);

/// <summary>
/// Yaskawa INFORM (JBI) reader. The rules intentionally follow the upstream project:
/// active CALL targets are followed, lines beginning with an apostrophe or COMM are ignored,
/// and each active SVSPOTMOV instruction contributes one weld point.
/// </summary>
public static class JbiParser
{
    private static readonly Regex CallRegex = new(
        @"\bCALL\s+(?:JOB:)?(?:""([^""]+)""|'([^']+)'|([^\s]+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SwitchRegex = new(
        @"^\s*SWITCH\s+(\S+)(?:\s+CASE\s+(\S+))?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex CaseRegex = new(
        @"^\s*CASE\s+(\S+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex BranchEndRegex = new(
        @"^\s*(?:DEFAULT|ENDSWITCH)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SpotRegex = new(
        @"^\s*SVSPOTMOV\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex DisabledRegex = new(
        @"^\s*COMM(?:\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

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

    public static ParsedJbi Parse(string filePath)
    {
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
            if (line[0] == '\'') continue;
            if (DisabledRegex.IsMatch(line)) continue;

            if (SpotRegex.IsMatch(line)) spotCount++;

            Match sw = SwitchRegex.Match(line);
            if (sw.Success)
            {
                string? inlineCase = sw.Groups[2].Success ? sw.Groups[2].Value : null;
                frames.Add(new SwitchFrame(sw.Groups[1].Value, inlineCase));
                continue;
            }

            Match ca = CaseRegex.Match(line);
            if (ca.Success)
            {
                if (frames.Count > 0) frames[^1].CaseValue = ca.Groups[1].Value;
                continue;
            }

            Match end = BranchEndRegex.Match(line);
            if (end.Success)
            {
                if (frames.Count > 0)
                {
                    if (line.StartsWith("DEFAULT", StringComparison.OrdinalIgnoreCase))
                        frames[^1].CaseValue = null;
                    else
                        frames.RemoveAt(frames.Count - 1);
                }
                continue;
            }

            Match call = CallRegex.Match(line);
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
