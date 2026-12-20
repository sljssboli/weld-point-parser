using System.Security.Cryptography;
using System.Text;
using WeldPointChecker.Core.Analysis;
using WeldPointChecker.Core.Ledger;
using WeldPointChecker.Core.Text;

namespace WeldPointChecker.Core.Pipeline;

/// <summary>
/// Maintains the Config numbers of the real UB workbooks: the CASE value of the I003
/// configuration switch (1, 2, 4, 8 … / 50 … / 60 …). I002 routing choices are deliberately
/// ignored. The mapping is keyed by the numeric Config value so history never shifts when
/// a firmware version adds new CASE branches.
/// </summary>
public static class ProfileMapper
{
    public static ProjectLedger FindOrCreate(LedgerState state, ProjectAnalysis analysis, string lineName, DateTimeOffset now)
    {
        string signature = ComputeSignature(analysis);
        ProjectLedger? project = state.Projects.FirstOrDefault(p =>
            string.Equals(p.Signature, signature, StringComparison.OrdinalIgnoreCase));

        if (project is null)
        {
            var currentStations = new HashSet<string>(
                analysis.Robots.Select(r => r.Station), StringComparer.OrdinalIgnoreCase);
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
    {
        string joined = string.Join("\u001E", analysis.Robots
            .Select(r => r.Station.ToUpperInvariant() + "\u001F" + r.RobotName.ToUpperInvariant())
            .OrderBy(s => s, StringComparer.Ordinal));
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(joined));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void UpdateMapping(ProjectLedger project, ProjectAnalysis analysis)
    {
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
                group = new ModelGroupLedger
                {
                    Key = observed.Key.ModelKey,
                    MainCase = observed.Key.MainCase,
                    Name = observed.Key.ModelName,
                    DisplayName = observed.Key.ModelDisplayName
                };
                project.Models.Add(group);
            }
            else
            {
                // Keep the latest canonical domain label (e.g. all 4(T1E*) variants merge
                // into 4(T1E)) while stable identity remains the MAIN CASE value.
                group.Name = observed.Key.ModelName;
                group.DisplayName = observed.Key.ModelDisplayName;
            }

            foreach (string rawKey in observed.Select(r => r.RawConfigKey).Distinct(StringComparer.Ordinal)
                         .OrderBy(k => int.TryParse(k, out int n) ? n : int.MaxValue)
                         .ThenBy(k => k, NaturalStringComparer.Instance))
            {
                if (group.Configs.Any(c => string.Equals(c.RawKey, rawKey, StringComparison.Ordinal))) continue;
                int lane = int.TryParse(rawKey, out int parsed) ? parsed : group.Configs.Count + 1;
                group.Configs.Add(new ConfigLaneLedger { RawKey = rawKey, Lane = lane });
            }
        }

        // Also persist models discovered structurally from MAIN's I001 wrapper branches even
        // when the site COMM-disabled them (e.g. T15/T11/T15C). This makes every real choice
        // visible to the engineer's manual switches without pre-selecting or auto-disabling it.
        foreach (ScopeModelCandidate candidate in analysis.ModelCatalog)
        {
            ModelGroupLedger? group = project.Models.FirstOrDefault(m =>
                string.Equals(m.Key, candidate.ModelKey, StringComparison.Ordinal));
            if (group is null)
            {
                group = new ModelGroupLedger
                {
                    Key = candidate.ModelKey,
                    MainCase = candidate.MainCase,
                    Name = candidate.ModelName,
                    DisplayName = candidate.ModelDisplayName
                };
                project.Models.Add(group);
            }
            if (group.Configs.Count == 0)
                group.Configs.Add(new ConfigLaneLedger { RawKey = "1", Lane = 1 });
        }
    }
}
