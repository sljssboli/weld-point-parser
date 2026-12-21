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

/// <summary>
/// JBI variable names used to interpret SWITCH/CASE decisions. I001/I003 are the historical
/// Yaskawa defaults; engineers can override either name per project without recompiling.
/// </summary>
public sealed record ScopeVariableNames(string MainProgramVariable, string ConfigVariable)
{
    public const string DefaultMainProgramVariable = "I001";
    public const string DefaultConfigVariable = "I003";

    public static ScopeVariableNames Default => new(DefaultMainProgramVariable, DefaultConfigVariable);

    public ScopeVariableNames Normalize()
    {
        string main = NormalizeVariableName(MainProgramVariable, DefaultMainProgramVariable);
        string config = NormalizeVariableName(ConfigVariable, DefaultConfigVariable);
        if (string.Equals(main, config, StringComparison.OrdinalIgnoreCase))
            config = DefaultConfigVariable;
        if (string.Equals(main, config, StringComparison.OrdinalIgnoreCase))
            main = DefaultMainProgramVariable;
        return new ScopeVariableNames(main, config);
    }

    public static string NormalizeVariableName(string? value, string fallback)
    {
        string trimmed = value?.Trim() ?? "";
        return trimmed.Length == 0 || trimmed.Any(char.IsWhiteSpace) || trimmed.Length > 32
            ? fallback
            : trimmed.ToUpperInvariant();
    }

    public static bool IsValidVariableName(string? value)
    {
        string trimmed = value?.Trim() ?? "";
        return trimmed.Length > 0 &&
               trimmed.Length <= 32 &&
               !trimmed.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));
    }
}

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
