namespace WeldPointChecker.Core.Analysis;

public enum DiagnosticSeverity
{
    Info,
    Warning
}

public sealed record AnalysisDiagnostic(
    DiagnosticSeverity Severity,
    string Code,
    string Message,
    string? File = null,
    int? Line = null);

public sealed record CaseDecision(string SwitchVariable, string Value)
{
    public override string ToString() => $"{SwitchVariable}={Value}";
}

public sealed record WeldProgramHit(string ProgramName, int SpotCount, int Occurrences);

public sealed record RawCheckRow(
    string Station,
    string Robot,
    string MainCase,
    string ModelName,
    string ModelKey,
    string ModelDisplayName,
    string RawConfigKey,
    string OriginalBranch,
    int SpotCount,
    IReadOnlyList<WeldProgramHit> WeldPrograms,
    string ExampleCallChain);

public sealed record RobotRoot(string Station, string RobotName, string RootPath);

public sealed record RobotAnalysis(
    string Station,
    string RobotName,
    string RootPath,
    IReadOnlyList<RawCheckRow> Rows,
    IReadOnlyList<AnalysisDiagnostic> Diagnostics);

/// <summary>
/// A main model discovered structurally from MAIN.JBI's I001 branch even when that branch is
/// COMM-disabled or produces no welding rows. It only describes available choices; it is never
/// a pre-selected/disabled filter by itself.
/// </summary>
public sealed record ScopeModelCandidate(
    string ModelKey,
    string MainCase,
    string ModelName,
    string ModelDisplayName);

public sealed record ProjectAnalysis(
    string SourcePath,
    DateTimeOffset AnalyzedAt,
    IReadOnlyList<RobotAnalysis> Robots,
    IReadOnlyList<AnalysisDiagnostic> Diagnostics)
{
    public IEnumerable<RawCheckRow> AllRows => Robots.SelectMany(r => r.Rows);
    public int DiscoveredRobotCount { get; init; } = Robots.Count;
    public IReadOnlyList<ScopeModelCandidate> ModelCatalog { get; init; } = [];
}

public static class ModelIdentity
{
    public const char KeySeparator = '\u001F';

    // In these Yaskawa lines the top-level SWITCH (normally I001) is the stable identity
    // of the car model. Directly called job names vary between robots (P04_T1E,
    // P04_T1ENEW, P04_T1E-1130 …) but still mean the same 主车型 group.
    public static string MakeKey(string mainCase, string modelName) =>
        string.IsNullOrWhiteSpace(mainCase) ? "0" : mainCase;

    public static string MakeDisplayName(string mainCase, string modelName) =>
        string.IsNullOrWhiteSpace(mainCase) || mainCase == "0"
            ? $"默认({modelName})"
            : $"{mainCase}({modelName})";
}
