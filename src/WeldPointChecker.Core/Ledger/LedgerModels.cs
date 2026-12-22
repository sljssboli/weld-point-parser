using System.Text.Json.Serialization;
using WeldPointChecker.Core.Analysis;

namespace WeldPointChecker.Core.Ledger;

public sealed class LedgerState
{
    public const int CurrentSchemaVersion = 7;
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    /// <summary>Portable factory directory this ledger belongs to; used to rebase paths after a move.</summary>
    public string? DataDirectory { get; set; }
    public string? OutputDirectory { get; set; }
    public string? LastWorkbookPath { get; set; }
    public List<ProjectLedger> Projects { get; set; } = [];
}

public sealed class ProjectLedger
{
    public string Signature { get; set; } = "";
    public string LineName { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    /// <summary>Last imported project path; also keeps a zero-run setup project reconnectable.</summary>
    public string? SourcePath { get; set; }
    public List<ModelGroupLedger> Models { get; set; } = [];
    public List<RunLedger> Runs { get; set; } = [];
    public ProjectScopeSettings Scope { get; set; } = new();
}

/// <summary>
/// Per-project scope switches and analysis settings. <see cref="ModelGroupLedger.Configs"/>
/// is filled from the real project while <see cref="ConfigsManual"/> is false (retaining
/// historical-only lanes), and is engineer-maintained after a manual add/delete. Lists here
/// store only keys explicitly switched off.
/// </summary>
public sealed class ProjectScopeSettings
{
    /// <summary>Variable that selects the main program number; default I001.</summary>
    public string MainProgramVariable { get; set; } = ScopeVariableNames.DefaultMainProgramVariable;
    /// <summary>Variable that selects the Config number; default I003.</summary>
    public string ConfigVariable { get; set; } = ScopeVariableNames.DefaultConfigVariable;
    /// <summary>
    /// Per-project static-analysis vocabulary: branch/call keywords, count instructions and
    /// comment/disable prefixes. Missing in older ledgers, where the defaults are used.
    /// </summary>
    public StaticAnalysisRules AnalysisRules { get; set; } = new();
    /// <summary>True only after the engineer explicitly added/removed a main program.</summary>
    public bool MainProgramsManual { get; set; }
    /// <summary>True only after the engineer explicitly added/removed a Config.</summary>
    public bool ConfigsManual { get; set; }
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
        ScopeVariableNames variables = new ScopeVariableNames(MainProgramVariable, ConfigVariable).Normalize();
        MainProgramVariable = variables.MainProgramVariable;
        ConfigVariable = variables.ConfigVariable;
        AnalysisRules ??= new StaticAnalysisRules();
        AnalysisRules.Normalize();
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
    /// <summary>Engineer-entered model code for this MAIN program number. Empty until filled.</summary>
    public string? ModelCode { get; set; }
    public bool ModelCodeIsManual { get; set; }
    public List<ConfigLaneLedger> Configs { get; set; } = [];

    public ConfigLaneLedger? FindConfig(string rawKey) =>
        Configs.FirstOrDefault(c => string.Equals(c.RawKey, rawKey, StringComparison.Ordinal));

    public void AddConfig(string rawKey, int lane)
    {
        if (FindConfig(rawKey) is not null) return;
        Configs.Add(new ConfigLaneLedger { RawKey = rawKey, Lane = lane });
        Configs = Configs.OrderBy(c => c.Lane).ThenBy(c => c.RawKey, StringComparer.Ordinal).ToList();
    }

    [JsonIgnore]
    public string ProgramLabel =>
        $"主程序 {(string.IsNullOrWhiteSpace(MainCase) ? Key : MainCase)}";

    /// <summary>
    /// Display names are never inferred from wrapper job names. Until the engineer types a
    /// model code the label stays the neutral program number. A manual code wins everywhere
    /// (scope panel, ledger table and exported workbook).
    /// </summary>
    public void NormalizeLabel()
    {
        if (ModelCodeIsManual && !string.IsNullOrWhiteSpace(ModelCode))
        {
            ModelCode = ModelCode.Trim();
            DisplayName = ModelCode;
        }
        else
        {
            ModelCode = null;
            ModelCodeIsManual = false;
            DisplayName = ProgramLabel;
        }
    }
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
