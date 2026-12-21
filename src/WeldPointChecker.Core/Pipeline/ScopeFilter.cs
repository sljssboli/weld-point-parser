using System.Globalization;
using WeldPointChecker.Core.Analysis;
using WeldPointChecker.Core.Ledger;

namespace WeldPointChecker.Core.Pipeline;

/// <summary>
/// Applies the per-project engineer switches. A Config participates only when the engineer
/// has manually added it to its main program and left it enabled. Original ledger runs are
/// never mutated: a filtered in-memory view is used for composition and display, so deleting
/// or re-adding a Config never destroys saved history.
/// </summary>
public static class ScopeFilter
{
    public static ProjectAnalysis Apply(ProjectAnalysis analysis, ProjectLedger project, ProjectScopeSettings scope)
    {
        scope.Normalize();
        var models = project.Models.ToDictionary(m => m.Key, StringComparer.Ordinal);
        var robots = new List<RobotAnalysis>();
        foreach (RobotAnalysis robot in analysis.Robots)
        {
            List<RawCheckRow> rows = robot.Rows
                .Where(r => IsRowIncluded(models, scope, r.ModelKey, r.RawConfigKey))
                .ToList();
            if (rows.Count > 0) robots.Add(robot with { Rows = rows });
        }
        return analysis with { Robots = robots };
    }

    /// <summary>Returns run clones whose Count dictionaries contain only manually added, enabled scopes.</summary>
    public static List<RunLedger> FilterRuns(
        IEnumerable<RunLedger> runs, ProjectLedger project, ProjectScopeSettings scope)
    {
        scope.Normalize();
        var result = new List<RunLedger>();
        foreach (RunLedger run in runs)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach ((string key, int count) in run.Counts)
            {
                string[] parts = key.Split('\u001F');
                if (parts.Length != 4)
                {
                    counts[key] = count;
                    continue;
                }
                string modelKey = parts[2];
                if (!scope.IsModelEnabled(modelKey)) continue;
                ModelGroupLedger? model = project.Models.FirstOrDefault(m =>
                    string.Equals(m.Key, modelKey, StringComparison.Ordinal));
                ConfigLaneLedger? config = model?.Configs.FirstOrDefault(c =>
                    string.Equals(c.Lane.ToString(CultureInfo.InvariantCulture), parts[3], StringComparison.Ordinal));
                if (config is null || !scope.IsConfigEnabled(modelKey, config.RawKey)) continue;
                counts[key] = count;
            }
            result.Add(new RunLedger
            {
                Timestamp = run.Timestamp,
                Label = run.Label,
                OutputPath = run.OutputPath,
                AuditPath = run.AuditPath,
                SourcePath = run.SourcePath,
                RowCount = counts.Count,
                Stations = run.Stations,
                Robots = run.Robots,
                Counts = counts
            });
        }
        return result;
    }

    public static bool IsRowIncluded(
        IReadOnlyDictionary<string, ModelGroupLedger> models, ProjectScopeSettings scope,
        string modelKey, string rawConfigKey)
    {
        return models.TryGetValue(modelKey, out ModelGroupLedger? model) &&
               model.FindConfig(rawConfigKey) is not null &&
               scope.IsConfigEnabled(modelKey, rawConfigKey);
    }
}
