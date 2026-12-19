using System.Globalization;
using WeldPointChecker.Core.Analysis;
using WeldPointChecker.Core.Excel;
using WeldPointChecker.Core.Ledger;
using WeldPointChecker.Core.Text;

namespace WeldPointChecker.Core.Pipeline;

public static class WorkbookComposer
{
    public sealed record ComposedWorkbook(
        WorkbookDocument Document,
        IReadOnlyList<PreviewRow> PreviewRows,
        CheckStatistics Statistics)
    {
        public int DiagnosticMessageCount { get; init; }
    }

    public static ComposedWorkbook Compose(
        ProjectAnalysis analysis,
        ProjectLedger project,
        IReadOnlyList<RunLedger> runs,
        string lineName,
        DateTimeOffset verifiedAt)
    {
        if (runs.Count == 0) throw new ArgumentException("至少需要一次核对记录。", nameof(runs));

        var modelsByKey = project.Models.ToDictionary(m => m.Key, StringComparer.Ordinal);
        var previousRuns = runs.Take(runs.Count - 1).ToList();
        var observedByKey = new Dictionary<string, RawCheckRow>(StringComparer.Ordinal);
        foreach (RawCheckRow row in analysis.AllRows)
            observedByKey[ObservedKey(row.Station, row.Robot, row.ModelKey, int.Parse(row.RawConfigKey, CultureInfo.InvariantCulture))] = row;

        var sheets = new List<WorkbookSheetModel>();
        var preview = new List<PreviewRow>();
        int observedRows = 0;
        int historicalOnlyRows = 0;
        int lastRunIndex = runs.Count - 1;

        foreach (var stationGroup in analysis.Robots
                     .GroupBy(r => r.Station)
                     .OrderBy(g => g.Key, NaturalStringComparer.Instance))
        {
            var robots = new List<WorkbookRobotModel>();
            foreach (RobotAnalysis robot in stationGroup.OrderBy(r => r.RobotName, NaturalStringComparer.Instance))
            {
                // The real UB workbooks list only configurations that the robot actually has.
                // Keep the current run's observed rows, plus any row that existed in a prior
                // run so removing a branch never erases its historical columns.
                var configsByModel = new Dictionary<string, SortedSet<int>>(StringComparer.Ordinal);
                foreach (RawCheckRow row in robot.Rows)
                {
                    int lane = int.Parse(row.RawConfigKey, CultureInfo.InvariantCulture);
                    AddConfig(configsByModel, row.ModelKey, lane);
                }

                foreach (RunLedger previous in previousRuns)
                {
                    foreach (string cellKey in previous.Counts.Keys)
                    {
                        string[] parts = cellKey.Split('\u001F');
                        if (parts.Length != 4) continue;
                        if (!string.Equals(parts[0], robot.Station, StringComparison.Ordinal) ||
                            !string.Equals(parts[1], robot.RobotName, StringComparison.Ordinal) ||
                            !int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int lane))
                            continue;
                        AddConfig(configsByModel, parts[2], lane);
                    }
                }

                string[] orderedModels = configsByModel.Keys
                    .OrderBy(k => modelsByKey.TryGetValue(k, out ModelGroupLedger? m) ? m.MainCase : k,
                        NaturalStringComparer.Instance)
                    .ThenBy(k => k, NaturalStringComparer.Instance)
                    .ToArray();

                var blocks = new List<WorkbookModelBlock>();
                foreach (string modelKey in orderedModels)
                {
                    modelsByKey.TryGetValue(modelKey, out ModelGroupLedger? model);
                    string displayName = model?.DisplayName
                        ?? robot.Rows.FirstOrDefault(r => r.ModelKey == modelKey)?.ModelDisplayName
                        ?? modelKey;
                    var lines = new List<WorkbookConfigLine>();

                    foreach (int lane in configsByModel[modelKey])
                    {
                        var counts = new List<int?>(runs.Count);
                        foreach (RunLedger run in runs)
                        {
                            string cellKey = RunLedger.CellKey(robot.Station, robot.RobotName, modelKey, lane);
                            counts.Add(run.Counts.TryGetValue(cellKey, out int count) ? count : null);
                        }
                        lines.Add(new WorkbookConfigLine(lane, counts));

                        string observedKey = ObservedKey(robot.Station, robot.RobotName, modelKey, lane);
                        if (observedByKey.TryGetValue(observedKey, out RawCheckRow? rawRow))
                        {
                            observedRows++;
                            int currentCount = counts[lastRunIndex] ?? rawRow.SpotCount;
                            preview.Add(new PreviewRow(
                                robot.Station,
                                robot.RobotName,
                                displayName,
                                lane,
                                currentCount,
                                currentCount.ToString(CultureInfo.InvariantCulture),
                                rawRow.OriginalBranch,
                                FormatWeldPrograms(rawRow.WeldPrograms),
                                rawRow.ExampleCallChain));
                        }
                        else
                        {
                            historicalOnlyRows++;
                        }
                    }
                    blocks.Add(new WorkbookModelBlock(displayName, lines));
                }

                robots.Add(new WorkbookRobotModel(robot.RobotName, blocks));
            }
            sheets.Add(new WorkbookSheetModel(stationGroup.Key, robots));
        }

        int distinctPrograms = analysis.Robots
            .SelectMany(robot => robot.Rows
                .SelectMany(row => row.WeldPrograms)
                .Select(hit => robot.RobotName + "\u001F" + hit.ProgramName))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        var document = new WorkbookDocument(
            $"{lineName}焊点统计表",
            verifiedAt,
            runs.Select(r => new WorkbookRunHeader(r.Label)).ToList(),
            sheets);

        var stats = new CheckStatistics(
            sheets.Count,
            analysis.Robots.Count,
            observedRows + historicalOnlyRows,
            observedRows,
            historicalOnlyRows,
            distinctPrograms,
            analysis.DiscoveredRobotCount);
        return new ComposedWorkbook(document, preview, stats)
        {
            DiagnosticMessageCount = analysis.Diagnostics
                .Select(d => d.Message)
                .Distinct(StringComparer.Ordinal)
                .Count()
        };
    }

    private static void AddConfig(Dictionary<string, SortedSet<int>> configsByModel, string modelKey, int lane)
    {
        if (!configsByModel.TryGetValue(modelKey, out SortedSet<int>? lanes))
        {
            lanes = [];
            configsByModel[modelKey] = lanes;
        }
        lanes.Add(lane);
    }

    private static string ObservedKey(string station, string robot, string modelKey, int lane) =>
        $"{station}\u001F{robot}\u001F{modelKey}\u001F{lane.ToString(CultureInfo.InvariantCulture)}";

    private static string FormatWeldPrograms(IReadOnlyList<WeldProgramHit> hits)
    {
        return string.Join(" + ", hits.Select(h =>
            h.Occurrences > 1
                ? $"{h.ProgramName} ×{h.Occurrences}（{h.SpotCount}点/次）"
                : $"{h.ProgramName}（{h.SpotCount}点）"));
    }
}
