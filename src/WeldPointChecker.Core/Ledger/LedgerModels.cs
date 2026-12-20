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
    public ProjectScopeSettings Scope { get; set; } = new();
}

/// <summary>
/// Per-project, engineer-controlled scope switches. Everything is enabled by default;
/// nothing is disabled automatically. Lists store keys explicitly switched off.
/// </summary>
public sealed class ProjectScopeSettings
{
    public List<string> DisabledModels { get; set; } = [];
    public Dictionary<string, List<string>> DisabledConfigs { get; set; } = new(StringComparer.Ordinal);

    public bool IsModelEnabled(string modelKey) =>
        !DisabledModels.Contains(modelKey, StringComparer.Ordinal);

    public bool IsConfigEnabled(string modelKey, string rawConfigKey) =>
        IsModelEnabled(modelKey) &&
        !(DisabledConfigs.TryGetValue(modelKey, out List<string>? disabled) &&
          disabled.Contains(rawConfigKey, StringComparer.Ordinal));

    public bool IsConfigSwitchedOff(string modelKey, string rawConfigKey) =>
        DisabledConfigs.TryGetValue(modelKey, out List<string>? disabled) &&
        disabled.Contains(rawConfigKey, StringComparer.Ordinal);

    public void Normalize()
    {
        DisabledModels = (DisabledModels ?? []).Where(m => !string.IsNullOrWhiteSpace(m)).Distinct(StringComparer.Ordinal).ToList();
        var clean = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach ((string model, List<string> configs) in DisabledConfigs ?? [])
        {
            if (string.IsNullOrWhiteSpace(model) || configs is null) continue;
            var values = configs.Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.Ordinal).ToList();
            if (values.Count > 0) clean[model] = values;
        }
        DisabledConfigs = clean;
    }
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
