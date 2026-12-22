using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Collections.Concurrent;
using WeldPointChecker.Core.Analysis;
using WeldPointChecker.Core.Pipeline;

namespace WeldPointChecker.Core.Ledger;

public sealed class LedgerStore(string statePath, string? workspaceRoot = null)
{
    private static readonly ConcurrentDictionary<string, object> SaveGates =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly string? _workspaceRoot = string.IsNullOrWhiteSpace(workspaceRoot)
        ? null
        : Path.GetFullPath(workspaceRoot);

    public string StatePath { get; } = Path.GetFullPath(statePath);

    public static string DefaultStatePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WeldPointChecker",
        "state.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public LedgerState Load()
    {
        if (!File.Exists(StatePath)) return new LedgerState();
        try
        {
            string json = File.ReadAllText(StatePath, Encoding.UTF8);
            LedgerState? state = JsonSerializer.Deserialize<LedgerState>(json, JsonOptions);
            if (state is null) return new LedgerState();
            switch (state.SchemaVersion)
            {
                case 3:
                    MigrateV3ToV4(state);
                    state.SchemaVersion = 4;
                    goto case 4;
                case 4:
                    MigrateV4ToV5(state);
                    state.SchemaVersion = 5;
                    goto case 5;
                case 5:
                    MigrateV5ToV6(state);
                    state.SchemaVersion = 6;
                    goto case 6;
                case 6:
                    MigrateV6ToV7(state);
                    state.SchemaVersion = 7;
                    break;
                case 7:
                    break;
                default:
                    // v1 numbered Config blocks sequentially. v2+ uses the real I003 CASE values
                    // and must not mix its history columns with the old layout.
                    return new LedgerState();
            }
            state.Projects ??= [];
            foreach (ProjectLedger project in state.Projects)
            {
                project.Scope ??= new ProjectScopeSettings();
                project.Scope.Normalize();
                foreach (ModelGroupLedger model in project.Models ?? [])
                {
                    model.Configs ??= [];
                    model.NormalizeLabel();
                }
            }
            state.LastWorkbookPath = string.IsNullOrWhiteSpace(state.LastWorkbookPath)
                ? null
                : state.LastWorkbookPath;
            // v1.8.2 renamed the product. Existing ledgers keep the stable WeldPointChecker
            // data directory, but the old default output folder still carries the retired
            // name in the UI. Point only the exact legacy default at the new folder; leave
            // custom output folders untouched and do not move any existing workbooks.
            if (IsLegacyDefaultOutputDirectory(state.OutputDirectory))
                state.OutputDirectory = CheckService.DefaultOutputDirectory;
            if (_workspaceRoot is not null)
                RebaseWorkspacePaths(state, _workspaceRoot);
            return state;
        }
        catch (JsonException)
        {
            // A damaged history index must not stop a fresh check. Keep the damaged file as
            // evidence for diagnosis and continue with a new ledger.
            try
            {
                string backup = StatePath + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".bak";
                File.Move(StatePath, backup, overwrite: false);
            }
            catch
            {
                // Ignore backup failures; the original state file is left untouched.
            }
            return new LedgerState();
        }
    }

    private static bool IsLegacyDefaultOutputDirectory(string? outputDirectory)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory)) return false;
        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputDirectory)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(CheckService.LegacyDefaultOutputDirectory)),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// v3 (v1.4.0) still carried wrapper-derived model names and invented Config 1 for
    /// COMM-disabled branches. Switch to neutral program-number labels and keep only Configs
    /// that actually occur in a saved run. Engineer scope selections stay untouched.
    /// </summary>
    private static void MigrateV3ToV4(LedgerState state)
    {
        foreach (ProjectLedger project in state.Projects ?? [])
        {
            var observedByModel = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
            foreach (RunLedger run in project.Runs ?? [])
            {
                foreach (string key in run.Counts.Keys)
                {
                    string[] parts = key.Split('\u001F');
                    if (parts.Length != 4 || !int.TryParse(parts[3], out int lane)) continue;
                    if (!observedByModel.TryGetValue(parts[2], out HashSet<int>? lanes))
                    {
                        lanes = [];
                        observedByModel[parts[2]] = lanes;
                    }
                    lanes.Add(lane);
                }
            }
            foreach (ModelGroupLedger model in project.Models ?? [])
            {
                observedByModel.TryGetValue(model.Key, out HashSet<int>? lanes);
                model.Configs = (model.Configs ?? []).Where(c => lanes is not null && lanes.Contains(c.Lane)).ToList();
                model.ModelCode = null;
                model.ModelCodeIsManual = false;
                model.NormalizeLabel();
                if (project.Scope is not null &&
                    project.Scope.DisabledConfigs.TryGetValue(model.Key, out List<string>? disabled))
                {
                    disabled.RemoveAll(raw => model.Configs.All(c => !string.Equals(c.RawKey, raw, StringComparison.Ordinal)));
                    if (disabled.Count == 0) project.Scope.DisabledConfigs.Remove(model.Key);
                }
            }
        }
    }

    /// <summary>
    /// v4 (v1.4/v1.5) pre-filled Config switches from the last scan. v5 makes Config an
    /// explicitly engineer-maintained list: old automatic choices are cleared, while the
    /// main-program switches, hand-entered model codes and all saved run history are kept.
    /// </summary>
    private static void MigrateV4ToV5(LedgerState state)
    {
        foreach (ProjectLedger project in state.Projects ?? [])
        {
            if (string.IsNullOrWhiteSpace(project.SourcePath))
                project.SourcePath = project.Runs.LastOrDefault()?.SourcePath;
            project.Scope ??= new ProjectScopeSettings();
            project.Scope.DisabledConfigs.Clear();
            foreach (ModelGroupLedger model in project.Models ?? [])
            {
                model.Configs ??= [];
                model.Configs.Clear();
                model.NormalizeLabel();
            }
        }
    }

    /// <summary>
    /// v6 adds engineer-editable static-analysis rules to each project scope. Existing variable
    /// names, scope switches, model codes and all history stay untouched; an old project uses
    /// the Yaskawa defaults (CALL/SWITCH/CASE/DEFAULT/ENDSWITCH, SVSPOTMOV, ' and COMM).
    /// </summary>
    private static void MigrateV5ToV6(LedgerState state)
    {
        foreach (ProjectLedger project in state.Projects ?? [])
        {
            project.Scope ??= new ProjectScopeSettings();
            project.Scope.AnalysisRules ??= new StaticAnalysisRules();
            project.Scope.AnalysisRules.Normalize();
        }
    }

    /// <summary>
    /// v7 introduces the byte-sized default scope and automatic project-derived filling.
    /// Lists explicitly maintained under v6 stay manual; otherwise the 1–16 / bit-address
    /// preset is installed and the next run refreshes it from the real project.
    /// </summary>
    private static void MigrateV6ToV7(LedgerState state)
    {
        foreach (ProjectLedger project in state.Projects ?? [])
        {
            project.Scope ??= new ProjectScopeSettings();
            project.Models ??= [];
            bool hadManualConfigs = project.Models.Any(model => model.Configs?.Count > 0);
            project.Scope.ConfigsManual = hadManualConfigs;
            project.Scope.MainProgramsManual = false;
            if (!hadManualConfigs)
            {
                List<string> preservedDisabledModels = [.. project.Scope.DisabledModels];
                ScopePresets.ApplyBuiltInDefaults(project);
                var validKeys = project.Models.Select(model => model.Key).ToHashSet(StringComparer.Ordinal);
                project.Scope.DisabledModels = preservedDisabledModels
                    .Where(validKeys.Contains)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
            }
        }
    }

    /// <summary>
    /// A factory workspace can be zipped, moved or handed over to another engineer. Recorded
    /// workbook/audit/output paths that lived inside the previous workspace root are remapped
    /// to the new root so the history keeps opening after the move.
    /// </summary>
    internal static void RebaseWorkspacePaths(LedgerState state, string newRoot)
    {
        string currentRoot = Path.GetFullPath(newRoot);
        string? previousRoot = string.IsNullOrWhiteSpace(state.DataDirectory)
            ? null
            : Path.GetFullPath(state.DataDirectory);
        state.DataDirectory = currentRoot;
        if (previousRoot is null ||
            string.Equals(previousRoot, currentRoot, StringComparison.OrdinalIgnoreCase))
            return;

        string oldPrefix = previousRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                           + Path.DirectorySeparatorChar;
        string newPrefix = currentRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                           + Path.DirectorySeparatorChar;

        string? Rebase(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return path;
            try
            {
                string full = Path.GetFullPath(path);
                if (full.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
                    return newPrefix + full[oldPrefix.Length..];
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Keep the original value; a malformed historical path must not block loading.
            }
            return path;
        }

        state.OutputDirectory = Rebase(state.OutputDirectory);
        state.LastWorkbookPath = Rebase(state.LastWorkbookPath);
        foreach (ProjectLedger project in state.Projects ?? [])
        {
            foreach (RunLedger run in project.Runs ?? [])
            {
                run.OutputPath = Rebase(run.OutputPath) ?? run.OutputPath;
                run.AuditPath = Rebase(run.AuditPath) ?? run.AuditPath;
            }
        }
    }

    public void Save(LedgerState state)
    {
        if (_workspaceRoot is not null) state.DataDirectory = _workspaceRoot;
        string fullPath = Path.GetFullPath(StatePath);
        object gate = SaveGates.GetOrAdd(fullPath, _ => new object());
        lock (gate)
        {
            string? directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            string json = JsonSerializer.Serialize(state, JsonOptions);
            Exception? lastError = null;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                string temp = fullPath + ".tmp-" + Guid.NewGuid().ToString("N");
                try
                {
                    using (var stream = new FileStream(
                               temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                    {
                        writer.Write(json);
                        writer.Flush();
                        stream.Flush(flushToDisk: true);
                    }
                    File.Move(temp, fullPath, overwrite: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    lastError = ex;
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best effort */ }
                    if (attempt < 4) Thread.Sleep(60 * (1 << attempt));
                }
                finally
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best effort */ }
                }
            }
            throw new IOException(
                $"无法写入台账文件：{fullPath}。请检查目标文件夹是否可写、文件是否被其他程序占用。",
                lastError);
        }
    }
}
