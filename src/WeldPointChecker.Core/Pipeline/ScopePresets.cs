using System.Globalization;
using WeldPointChecker.Core.Analysis;
using WeldPointChecker.Core.Ledger;

namespace WeldPointChecker.Core.Pipeline;

/// <summary>
/// Built-in byte-sized scope presets and the automatic project-derived scope.
/// Main-program numbers and Config values are both bytes (0–255); the generic preset uses
/// main programs 1–16 and the bit-address Config set 1,2,4,8,16,32,64,128.
/// </summary>
public static class ScopePresets
{
    public const int MinValue = 0;
    public const int MaxValue = 255;

    public static readonly IReadOnlyList<int> DefaultMainPrograms =
        Enumerable.Range(1, 16).ToArray();
    public static readonly IReadOnlyList<int> DefaultConfigs =
        [1, 2, 4, 8, 16, 32, 64, 128];

    public static bool IsByteValue(int value) => value is >= MinValue and <= MaxValue;

    /// <summary>
    /// Replaces the project scope with the generic preset: 16 main programs, each carrying the
    /// eight bit-address Configs. Existing manual model codes for matching program numbers are
    /// retained; stale disabled switches are cleared because the lists themselves changed.
    /// </summary>
    public static void ApplyBuiltInDefaults(ProjectLedger project)
    {
        var previous = (project.Models ?? []).ToDictionary(m => m.Key, StringComparer.Ordinal);
        var models = new List<ModelGroupLedger>();
        foreach (int main in DefaultMainPrograms)
        {
            string key = main.ToString(CultureInfo.InvariantCulture);
            if (!previous.TryGetValue(key, out ModelGroupLedger? model))
            {
                model = new ModelGroupLedger
                {
                    Key = key,
                    MainCase = key,
                    Name = "主程序"
                };
            }
            model.Key = key;
            model.MainCase = key;
            model.Configs = DefaultConfigs
                .Select(value => new ConfigLaneLedger
                {
                    RawKey = value.ToString(CultureInfo.InvariantCulture),
                    Lane = value
                })
                .ToList();
            model.NormalizeLabel();
            models.Add(model);
        }
        project.Models = models;

        ProjectScopeSettings scope = project.Scope ??= new ProjectScopeSettings();
        scope.DisabledModels.Clear();
        scope.DisabledConfigs.Clear();
    }

    /// <summary>
    /// When the engineer has not manually maintained a list, refresh it from the real project:
    /// main programs come from the analysed MAIN branches and Configs from the observed CASE
    /// values. A structurally discovered main program with no active observed Config keeps an
    /// empty list: it remains visible as a MAIN candidate, but never pretends to have rows.
    /// </summary>
    public static void AutoFillFromAnalysis(ProjectLedger project, ProjectAnalysis analysis)
    {
        ProjectScopeSettings scope = project.Scope ??= new ProjectScopeSettings();
        Dictionary<string, SortedSet<int>> historicalLanes = CollectHistoricalLanes(project);

        if (!scope.MainProgramsManual && analysis.ModelCatalog.Count > 0)
        {
            var existing = (project.Models ?? []).ToDictionary(m => m.Key, StringComparer.Ordinal);
            var models = new List<ModelGroupLedger>();
            foreach (ScopeModelCandidate candidate in analysis.ModelCatalog)
            {
                if (!existing.TryGetValue(candidate.ModelKey, out ModelGroupLedger? model))
                {
                    model = new ModelGroupLedger
                    {
                        Key = candidate.ModelKey,
                        MainCase = candidate.MainCase
                    };
                }
                model.Key = candidate.ModelKey;
                model.MainCase = candidate.MainCase;
                if (!model.ModelCodeIsManual)
                {
                    model.Name = candidate.ModelName;
                    model.NormalizeLabel();
                }
                models.Add(model);
            }

            // The automatic main-program list follows the current MAIN catalogue, but a main
            // program that already produced ledger rows must stay visible so its historical
            // columns are never dropped. Candidates that never had any rows remain empty.
            foreach (KeyValuePair<string, ModelGroupLedger> pair in existing)
            {
                if (models.Any(m => string.Equals(m.Key, pair.Key, StringComparison.Ordinal))) continue;
                if (!historicalLanes.ContainsKey(pair.Key)) continue;
                pair.Value.NormalizeLabel();
                models.Add(pair.Value);
            }
            project.Models = models;
        }

        if (!scope.ConfigsManual)
        {
            foreach (ModelGroupLedger model in project.Models)
            {
                var lanes = new SortedSet<int>(analysis.AllRows
                    .Where(row => string.Equals(row.ModelKey, model.Key, StringComparison.Ordinal))
                    .Select(row => int.TryParse(row.RawConfigKey, NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out int value) && IsByteValue(value)
                        ? value
                        : (int?)null)
                    .Where(value => value.HasValue)
                    .Select(value => value!.Value)
                    .Distinct()
                    .ToList());
                // Configs that only exist in saved runs are kept as historical-only rows (the
                // current date column stays empty); "current" Configs alone must not erase history.
                if (historicalLanes.TryGetValue(model.Key, out SortedSet<int>? history))
                    lanes.UnionWith(history);
                if (lanes.Count > 0)
                {
                    model.Configs = lanes
                        .Select(value => new ConfigLaneLedger
                        {
                            RawKey = value.ToString(CultureInfo.InvariantCulture),
                            Lane = value
                        })
                        .ToList();
                }
                else
                {
                    // Auto mode describes the real project. The generic bit-address default is
                    // only for the explicit preset/reset path, never a fabricated observed row.
                    model.Configs.Clear();
                }
            }
        }

        // Lists may have changed while old disable switches are still present. Keep switches
        // only where the corresponding real/default entry still exists.
        var keys = project.Models.Select(model => model.Key).ToHashSet(StringComparer.Ordinal);
        scope.DisabledModels.RemoveAll(key => !keys.Contains(key));
        foreach (string modelKey in scope.DisabledConfigs.Keys.ToList())
        {
            ModelGroupLedger? model = project.Models.FirstOrDefault(m =>
                string.Equals(m.Key, modelKey, StringComparison.Ordinal));
            if (model is null)
            {
                scope.DisabledConfigs.Remove(modelKey);
                continue;
            }
            List<string> disabled = scope.DisabledConfigs[modelKey];
            disabled.RemoveAll(raw => model.FindConfig(raw) is null);
            if (disabled.Count == 0) scope.DisabledConfigs.Remove(modelKey);
        }
    }

    private static Dictionary<string, SortedSet<int>> CollectHistoricalLanes(ProjectLedger project)
    {
        var result = new Dictionary<string, SortedSet<int>>(StringComparer.Ordinal);
        foreach (RunLedger run in project.Runs ?? [])
        {
            if (run.Counts is null) continue;
            foreach (string cellKey in run.Counts.Keys)
            {
                string[] parts = cellKey.Split('\u001F');
                if (parts.Length != 4) continue;
                if (!int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out int lane) || !IsByteValue(lane))
                    continue;
                if (!result.TryGetValue(parts[2], out SortedSet<int>? lanes))
                {
                    lanes = [];
                    result[parts[2]] = lanes;
                }
                lanes.Add(lane);
            }
        }
        return result;
    }

    public static void ApplyDefaultConfigs(ModelGroupLedger model)
    {
        model.Configs = DefaultConfigs
            .Select(value => new ConfigLaneLedger
            {
                RawKey = value.ToString(CultureInfo.InvariantCulture),
                Lane = value
            })
            .ToList();
    }
}
