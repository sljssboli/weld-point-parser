using System.Security.Cryptography;
using System.Text;
using WeldPointChecker.Core.Analysis;
using WeldPointChecker.Core.Ledger;
using WeldPointChecker.Core.Text;

namespace WeldPointChecker.Core.Pipeline;

/// <summary>
/// Maintains the project profile and observed main-program groups. The Config variable is
/// configurable per project (I003 by default). The persisted Config list is either filled
/// from the project or engineer-maintained, and is applied as the active scope. I002 routing
/// choices are deliberately ignored.
/// </summary>
public static class ProfileMapper
{
    /// <summary>Finds the project that an input would reuse, before its rows are analysed.</summary>
    public static ProjectLedger? FindExisting(LedgerState state, IReadOnlyList<RobotRoot> roots) =>
        FindReusable(state, ComputeSignature(roots), roots.Select(r => r.Station));

    private static ProjectLedger? FindReusable(
        LedgerState state, string signature, IEnumerable<string> currentStationSequence)
    {
        ProjectLedger? project = state.Projects.FirstOrDefault(p =>
            string.Equals(p.Signature, signature, StringComparison.OrdinalIgnoreCase));
        if (project is null)
        {
            var currentStations = new HashSet<string>(
                currentStationSequence, StringComparer.OrdinalIgnoreCase);
            ProjectLedger? best = null;
            double bestOverlap = 0;
            foreach (ProjectLedger candidate in state.Projects.Where(p => p.Runs.Count > 0))
            {
                var oldStations = new HashSet<string>(
                    candidate.Runs[^1].Stations, StringComparer.OrdinalIgnoreCase);
                int intersection = oldStations.Count(s => currentStations.Contains(s));
                int union = oldStations.Count + currentStations.Count - intersection;
                double overlap = union == 0 ? 0 : (double)intersection / union;
                if (overlap >= 0.5 && overlap > bestOverlap)
                {
                    best = candidate;
                    bestOverlap = overlap;
                }
            }
            project = best;
        }
        return project;
    }

    public static ProjectLedger FindOrCreate(LedgerState state, ProjectAnalysis analysis, string lineName, DateTimeOffset now)
    {
        string signature = ComputeSignature(analysis);
        ProjectLedger? project = FindReusable(
            state, signature, analysis.Robots.Select(r => r.Station));

        if (project is null)
        {
            project = new ProjectLedger
            {
                Signature = signature,
                LineName = lineName,
                CreatedAt = now.ToString("O")
            };
            state.Projects.Add(project);
        }
        else
        {
            project.Signature = signature;
            project.LineName = lineName;
        }

        UpdateMapping(project, analysis);
        return project;
    }

    public static string ComputeSignature(ProjectAnalysis analysis)
        => ComputeSignature(analysis.Robots.Select(r => (r.Station, r.RobotName)));

    public static string ComputeSignature(IReadOnlyList<RobotRoot> roots)
        => ComputeSignature(roots.Select(r => (r.Station, r.RobotName)));

    private static string ComputeSignature(IEnumerable<(string Station, string RobotName)> robots)
    {
        string joined = string.Join("\u001E", robots
            .Select(r => r.Station.ToUpperInvariant() + "\u001F" + r.RobotName.ToUpperInvariant())
            .OrderBy(s => s, StringComparer.Ordinal));
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(joined));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void UpdateMapping(ProjectLedger project, ProjectAnalysis analysis)
    {
        bool mainProgramsManual = project.Scope?.MainProgramsManual == true;
        var models = analysis.AllRows
            .GroupBy(r => new { r.ModelKey, r.MainCase, r.ModelName, r.ModelDisplayName })
            .OrderBy(g => g.Key.MainCase, NaturalStringComparer.Instance)
            .ThenBy(g => g.Key.ModelName, NaturalStringComparer.Instance)
            .ToList();

        foreach (var observed in models)
        {
            ModelGroupLedger? group = project.Models.FirstOrDefault(m =>
                string.Equals(m.Key, observed.Key.ModelKey, StringComparison.Ordinal));
            if (group is null)
            {
                if (mainProgramsManual) continue;
                group = new ModelGroupLedger
                {
                    Key = observed.Key.ModelKey,
                    MainCase = observed.Key.MainCase,
                    Name = observed.Key.ModelName
                };
                project.Models.Add(group);
            }
            else
            {
                // Wrapper job names are only an internal hint. The engineer-owned model code
                // (or the neutral "主程序 N" label) is what the UI and workbook display.
                group.Name = observed.Key.ModelName;
            }
            group.NormalizeLabel();
        }

        // Also persist models discovered structurally from MAIN's configured main-program
        // variable wrapper branches even
        // when the site COMM-disabled them. This makes every real program-number choice
        // visible to the engineer's manual switches without pre-selecting or auto-disabling it.
        foreach (ScopeModelCandidate candidate in analysis.ModelCatalog)
        {
            ModelGroupLedger? group = project.Models.FirstOrDefault(m =>
                string.Equals(m.Key, candidate.ModelKey, StringComparison.Ordinal));
            if (group is null)
            {
                if (mainProgramsManual) continue;
                group = new ModelGroupLedger
                {
                    Key = candidate.ModelKey,
                    MainCase = candidate.MainCase,
                    Name = candidate.ModelName
                };
                project.Models.Add(group);
            }
            // Config membership is filled later by ScopePresets.AutoFillFromAnalysis (when the
            // engineer has not taken it over) or maintained by hand in the scope panel.
            group.NormalizeLabel();
        }
    }
}
