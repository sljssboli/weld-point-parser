namespace WeldPointChecker.Core.Pipeline;

public sealed class CheckOptions
{
    public string? OutputDirectory { get; set; }
    public string? StatePath { get; set; }
    /// <summary>Portable factory directory that owns the ledger; enables path rebasing after moves.</summary>
    public string? DataDirectory { get; set; }
    public string? LineName { get; set; }
}

public sealed record CheckStatistics(
    int StationCount,
    int RobotCount,
    int ConfigRowCount,
    int ObservedRowCount,
    int HistoricalOnlyRowCount,
    int DistinctWeldProgramCount,
    int ScannedRobotCount = 0);

public sealed record PreviewRow(
    string Station,
    string Robot,
    string Model,
    int Config,
    int Count,
    string CountText,
    string RawConfig,
    string WeldPrograms,
    string CallChain);

public sealed class CheckOutcome
{
    public required string WorkbookPath { get; init; }
    public required string AuditPath { get; init; }
    public required string SourcePath { get; init; }
    public required string LineName { get; init; }
    public required DateTimeOffset VerifiedAt { get; init; }
    public required string ColumnLabel { get; init; }
    public required int RunNumber { get; init; }
    public required bool IsFirstRun { get; init; }
    public required CheckStatistics Statistics { get; init; }
    public required IReadOnlyList<PreviewRow> PreviewRows { get; init; }
    public required IReadOnlyList<string> Warnings { get; init; }
    public required string OutputDirectory { get; init; }
}
