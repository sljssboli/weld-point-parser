namespace WeldPointChecker.Core.Ledger;

public sealed class LedgerState
{
    public const int CurrentSchemaVersion = 3;
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string? OutputDirectory { get; set; }
    public string? LastWorkbookPath { get; set; }
    public List<ProjectLedger> Projects { get; set; } = [];
}

public sealed class ProjectLedger
{
    public string Signature { get; set; } = "";
    public string LineName { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public List<ModelGroupLedger> Models { get; set; } = [];
    public List<RunLedger> Runs { get; set; } = [];
}

public sealed class ModelGroupLedger
{
    public string Key { get; set; } = "";
    public string MainCase { get; set; } = "";
    public string Name { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public List<ConfigLaneLedger> Configs { get; set; } = [];
}

public sealed class ConfigLaneLedger
{
    public string RawKey { get; set; } = "";
    public int Lane { get; set; }
}

public sealed class RunLedger
{
    public string Timestamp { get; set; } = "";
    public string Label { get; set; } = "";
    public string OutputPath { get; set; } = "";
    public string AuditPath { get; set; } = "";
    public string SourcePath { get; set; } = "";
    public int RowCount { get; set; }
    public List<string> Stations { get; set; } = [];
    public List<string> Robots { get; set; } = [];
    public Dictionary<string, int> Counts { get; set; } = new(StringComparer.Ordinal);

    public static string CellKey(string station, string robot, string modelKey, int lane) =>
        $"{station}\u001F{robot}\u001F{modelKey}\u001F{lane}";
}
