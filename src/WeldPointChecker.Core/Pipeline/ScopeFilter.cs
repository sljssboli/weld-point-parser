using System.Globalization;
using WeldPointChecker.Core.Analysis;
using WeldPointChecker.Core.Ledger;

namespace WeldPointChecker.Core.Pipeline;

/// <summary>
/// Applies the per-project engineer switches. All switches start enabled; rows are removed
/// only after the engineer explicitly turns a main model or Config off. Original ledger runs
/// are never mutated: a filtered in-memory view is used for composition and display, so
/// re-enabling a switch can expose the prior history again.
/// </summary>
public static class ScopeFilter
{
    public static ProjectAnalysis Apply(ProjectAnalysis analysis, ProjectScopeSettings scope)
    {
        scope.Normalize();
        var robots = new List<RobotAnalysis>();
        foreach (RobotAnalysis robot in analysis.Robots)
        {
            List<RawCheckRow> rows = robot.Rows
                .Where(r => scope.IsConfigEnabled(r.ModelKey, r.RawConfigKey))
                .ToList();
            if (rows.Count > 0) robots.Add(robot with { Rows = rows });
        }
        return analysis with { Robots = robots };
    }

    /// <summary>Returns run clones whose Count dictionaries contain only enabled scopes.</summary>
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
                string rawConfig = RawConfigKeyForLane(project, modelKey, parts[3]);
                if (!scope.IsConfigEnabled(modelKey, rawConfig)) continue;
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

    private static string RawConfigKeyForLane(ProjectLedger project, string modelKey, string lane)
    {
        ModelGroupLedger? model = project.Models.FirstOrDefault(m =>
            string.Equals(m.Key, modelKey, StringComparison.Ordinal));
        ConfigLaneLedger? config = model?.Configs.FirstOrDefault(c =>
            string.Equals(c.Lane.ToString(CultureInfo.InvariantCulture), lane, StringComparison.Ordinal));
        return config?.RawKey ?? lane;
    }
}
