using System.Globalization;
using System.Text.RegularExpressions;
using WeldPointChecker.Core.Text;
using WeldPointChecker.Core.Workflow;

namespace WeldPointChecker.Core.Analysis;

/// <summary>
/// Traces every active CALL path starting at MAIN.JBI. Each path accumulates the active
/// SWITCH/CASE choices, the reached welding programs, and their SVSPOTMOV counts.
/// </summary>
public sealed class ProjectAnalyzer
{
    private const int MaxCallDepth = 96;
    private static readonly Regex ProgramPrefixRegex = new(
        @"^P\d+[_\-\s]+(.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Lightweight startup refresh: only enumerate the real MAIN/I001 model choices.</summary>
    public static IReadOnlyList<ScopeModelCandidate> DiscoverModelCatalog(string projectRoot)
    {
        IReadOnlyList<RobotRoot> roots = RobotDiscovery.Discover(Path.GetFullPath(projectRoot));
        return ScopeCatalogScanner.Discover(roots);
    }

    public ProjectAnalysis Analyze(
        string projectRoot,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default,
        IProgress<WorkflowSignal>? workflow = null)
    {
        string root = Path.GetFullPath(projectRoot);
        workflow?.Report(new WorkflowSignal(WorkflowStepIds.LocateMain, "正在扫描工程目录，定位 MAIN.JBI …"));
        IReadOnlyList<RobotRoot> roots = RobotDiscovery.Discover(root, progress);
        string firstMain = Path.GetRelativePath(root, Path.Combine(roots[0].RootPath, "MAIN.JBI"))
            .Replace('\\', '/');
        string[] stations = roots.Select(r => r.Station).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, NaturalStringComparer.Instance).ToArray();
        workflow?.Report(new WorkflowSignal(WorkflowStepIds.LocateMain,
            $"找到 {roots.Count} 个 MAIN.JBI · 首个 {firstMain}"));
        string stationPreview = string.Join("、", stations.Take(5)) + (stations.Length > 5 ? "…" : "");
        workflow?.Report(new WorkflowSignal(WorkflowStepIds.Discover,
            $"{roots.Count} 台机器人 · {stations.Length} 个工位（{stationPreview}）"));
        var rawRobots = new List<RobotAnalysis>();

        workflow?.Report(new WorkflowSignal(WorkflowStepIds.ParseMain,
            $"准备读取 {roots.Count} 个 MAIN.JBI 主程序"));
        workflow?.Report(new WorkflowSignal(WorkflowStepIds.TraceCalls,
            $"沿 CALL 追踪 {roots.Count} 台机器人的调用链 …"));
        for (int rootIndex = 0; rootIndex < roots.Count; rootIndex++)
        {
            RobotRoot robotRoot = roots[rootIndex];
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report($"正在追踪 {robotRoot.Station} / {robotRoot.RobotName} …");
            workflow?.Report(new WorkflowSignal(WorkflowStepIds.TraceCalls,
                $"正在追踪 {rootIndex + 1}/{roots.Count}：{robotRoot.Station} / {robotRoot.RobotName}"));
            RobotAnalysis result = new RobotTracer(robotRoot).Trace(cancellationToken);
            rawRobots.Add(result);
        }

        var rawRows = rawRobots.SelectMany(r => r.Rows).ToList();
        string mainCases = string.Join("、", rawRows.Select(r => r.MainCase).Distinct(StringComparer.Ordinal)
            .OrderBy(s => s, NaturalStringComparer.Instance));
        string configCases = string.Join("、", rawRows.Select(r => r.RawConfigKey).Distinct(StringComparer.Ordinal)
            .OrderBy(s => int.TryParse(s, out int parsed) ? parsed : int.MaxValue)
            .ThenBy(s => s, NaturalStringComparer.Instance).Take(12));
        workflow?.Report(new WorkflowSignal(WorkflowStepIds.TraceCalls,
            $"已追踪 {roots.Count} 台机器人 · 到达 {rawRows.Count} 条配置分支"));
        workflow?.Report(new WorkflowSignal(WorkflowStepIds.SwitchCases,
            $"I001 主车型 {mainCases} · I003 Config 值 {configCases}" +
            (rawRows.Select(r => r.RawConfigKey).Distinct(StringComparer.Ordinal).Count() > 12 ? "…" : "")));
        int weldPrograms = rawRows.SelectMany(r => r.WeldPrograms)
            .Select(h => h.ProgramName).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        workflow?.Report(new WorkflowSignal(WorkflowStepIds.WeldProgram,
            $"识别到 {weldPrograms} 个含 SVSPOTMOV 的焊接程序"));
        workflow?.Report(new WorkflowSignal(WorkflowStepIds.SpotCount,
            $"按 SVSPOTMOV 汇总 {rawRows.Count} 条车型 / Config 行"));

        Dictionary<string, string> canonicalNames = BuildCanonicalModelNames(rawRobots);
        var included = new List<RobotAnalysis>();
        var diagnostics = new List<AnalysisDiagnostic>();
        foreach (RobotAnalysis rawRobot in rawRobots)
        {
            diagnostics.AddRange(rawRobot.Diagnostics);
            var canonicalRows = rawRobot.Rows
                .Select(row =>
                {
                    string modelName = row.MainCase == "0"
                        ? "主程序"
                        : canonicalNames.TryGetValue(row.MainCase, out string? name) ? name : row.ModelName;
                    return row with
                    {
                        ModelName = modelName,
                        ModelKey = ModelIdentity.MakeKey(row.MainCase, modelName),
                        ModelDisplayName = ModelIdentity.MakeDisplayName(row.MainCase, modelName)
                    };
                })
                .OrderBy(r => r.MainCase, NaturalStringComparer.Instance)
                .ThenBy(r => r.RawConfigKey.Length)
                .ThenBy(r => r.RawConfigKey, NaturalStringComparer.Instance)
                .ToList();

            var normalizedRobot = rawRobot with { Rows = canonicalRows };
            if (canonicalRows.Count > 0)
            {
                included.Add(normalizedRobot);
                continue;
            }

            int missingCount = rawRobot.Diagnostics.Count(d => d.Code == "MissingJob");
            string message = missingCount >= 5
                ? $"{rawRobot.Station} / {rawRobot.RobotName}：未生成任何核对行，已跳过写入工作表。" +
                  $"生产调用链缺少多个子程序（{missingCount} 处缺失提示），无法确认焊点数，请先补全对应 JBI。"
                : $"{rawRobot.Station} / {rawRobot.RobotName}：沿 MAIN.JBI 未到达有效的 SVSPOTMOV 焊接程序，" +
                  "未写入焊点核对表。" +
                  (missingCount > 0 ? $"另有 {missingCount} 处缺失子程序提示，详见核对明细 JSON。" : "");
            diagnostics.Add(new AnalysisDiagnostic(
                DiagnosticSeverity.Warning,
                "RobotSkipped",
                message));
        }

        progress?.Report(
            $"调用链追踪完成：扫描 {rawRobots.Count} 台机器人，{included.Count} 台形成焊点行，共 {included.Sum(r => r.Rows.Count)} 条配置分支");
        var catalog = ScopeCatalogScanner.Discover(roots).ToDictionary(c => c.ModelKey, StringComparer.Ordinal);
        foreach (RobotAnalysis robot in included)
        {
            foreach (RawCheckRow row in robot.Rows)
            {
                catalog[row.ModelKey] = new ScopeModelCandidate(
                    row.ModelKey, row.MainCase, row.ModelName, row.ModelDisplayName);
            }
        }
        return new ProjectAnalysis(root, DateTimeOffset.Now, included, diagnostics)
        {
            DiscoveredRobotCount = rawRobots.Count,
            ModelCatalog = catalog.Values.OrderBy(c => c.MainCase, NaturalStringComparer.Instance).ToList()
        };
    }

    private static Dictionary<string, string> BuildCanonicalModelNames(IReadOnlyList<RobotAnalysis> robots)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var byMainCase = robots
            .SelectMany(robot => robot.Rows.Select(row => new
            {
                RobotId = robot.Station + "\u001F" + robot.RobotName,
                row.MainCase,
                row.ModelName
            }))
            .GroupBy(x => x.MainCase, StringComparer.Ordinal);

        foreach (var group in byMainCase)
        {
            // A main case can be dispatched to different versioned wrappers on different
            // robots (T1E, T1E-NEW, T1ENEW, T1E-1130). Pick the name used by the largest
            // number of robots; this reliably yields the domain label used by the workbook.
            string selected = group
                .GroupBy(x => x.ModelName, StringComparer.OrdinalIgnoreCase)
                .Select(g => new
                {
                    Name = g.Key,
                    Robots = g.Select(x => x.RobotId).Distinct(StringComparer.OrdinalIgnoreCase).Count()
                })
                .OrderByDescending(x => x.Robots)
                .ThenBy(x => x.Name.Length)
                .ThenBy(x => x.Name, NaturalStringComparer.Instance)
                .First().Name;
            result[group.Key] = selected;
        }
        return result;
    }

    private sealed class RobotTracer(RobotRoot root)
    {
        private readonly ProgramCatalog _catalog = new(root.RootPath);
        private readonly List<AnalysisDiagnostic> _diagnostics = [];
        private readonly HashSet<string> _seenDiagnostics = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Aggregate> _aggregates = new(StringComparer.Ordinal);

        public RobotAnalysis Trace(CancellationToken cancellationToken)
        {
            ProgramCatalog.ResolveMainResult main = _catalog.ResolveMain();
            if (main.Error is not null)
                throw new WeldInputException($"{root.Station} / {root.RobotName}：{main.Error}");

            string mainPath = main.FullPath!;
            ParsedJbi mainProgram;
            try
            {
                mainProgram = _catalog.Load(mainPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException)
            {
                throw new WeldInputException(
                    $"{root.Station} / {root.RobotName}：MAIN.JBI 无法读取。\n{ex.Message}", ex);
            }

            var ancestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { mainPath };
            var state = new WalkState(
                Program: mainProgram,
                FullPath: mainPath,
                Model: null,
                ConfigDecisions: Array.Empty<CaseDecision>(),
                Chain: mainProgram.FileName,
                Ancestors: ancestors);

            Walk(state, depth: 0, cancellationToken);

            var rows = _aggregates
                .Select(kvp => new RawCheckRow(
                    Station: root.Station,
                    Robot: root.RobotName,
                    MainCase: kvp.Value.ModelMainCase,
                    ModelName: kvp.Value.ModelName,
                    ModelKey: kvp.Value.ModelKey,
                    ModelDisplayName: kvp.Value.ModelDisplayName,
                    RawConfigKey: kvp.Value.RawConfigKey,
                    OriginalBranch: kvp.Value.OriginalBranch,
                    SpotCount: kvp.Value.TotalSpots,
                    WeldPrograms: kvp.Value.Hits
                        .Select(h => new WeldProgramHit(h.Key, h.Value.SpotPerOccurrence, h.Value.Occurrences))
                        .OrderBy(h => h.ProgramName, NaturalStringComparer.Instance)
                        .ToList(),
                    ExampleCallChain: kvp.Value.ExampleChain))
                .OrderBy(r => r.MainCase, NaturalStringComparer.Instance)
                .ThenBy(r => r.ModelName, NaturalStringComparer.Instance)
                .ThenBy(r => r.RawConfigKey, NaturalStringComparer.Instance)
                .ToList();

            return new RobotAnalysis(root.Station, root.RobotName, root.RootPath, rows, _diagnostics.ToList());
        }

        private void Walk(WalkState state, int depth, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Record a welding program as soon as it is reached. Its helper calls (Run_Seg,
            // Coll_Req, …) form a tree with many terminal leaves; recording at every leaf would
            // count the same SVSPOTMOV block dozens of times. This mirrors upstream trace_weld_jobs,
            // which emits one result whenever a program with SVSPOTMOV instructions is entered.
            if (state.Program.SpotCount > 0)
            {
                ModelInfo hitModel = state.Model ?? DefaultModel;
                ConfigSelection selectedConfig = SelectConfig(state.ConfigDecisions);
                string hitAggregateKey = hitModel.Key + "\u001E" + selectedConfig.RawKey;
                if (!_aggregates.TryGetValue(hitAggregateKey, out Aggregate? hitAggregate))
                {
                    hitAggregate = new Aggregate
                    {
                        ModelMainCase = hitModel.MainCase,
                        ModelName = hitModel.Name,
                        ModelKey = hitModel.Key,
                        ModelDisplayName = hitModel.DisplayName,
                        RawConfigKey = selectedConfig.RawKey,
                        OriginalBranch = selectedConfig.OriginalBranch,
                        ExampleChain = state.Chain
                    };
                    _aggregates.Add(hitAggregateKey, hitAggregate);
                }
                hitAggregate.TotalSpots += state.Program.SpotCount;
                if (string.IsNullOrEmpty(hitAggregate.ExampleChain)) hitAggregate.ExampleChain = state.Chain;
                string hitProgramName = state.Program.FileName;
                HitCount oldHit = hitAggregate.Hits.TryGetValue(hitProgramName, out HitCount found)
                    ? found
                    : default;
                hitAggregate.Hits[hitProgramName] = new HitCount(
                    state.Program.SpotCount,
                    oldHit.Occurrences + 1);
            }

            foreach (JbiCallSite call in state.Program.Calls)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string source = state.Program.FileName;
                ProgramCatalog.CallResolution resolution = _catalog.Resolve(call.JobName);
                if (resolution.FullPath is null)
                {
                    AddDiagnostic(
                        "MissingJob",
                        resolution.Error ?? $"找不到被调用的子程序：{call.JobName}",
                        source,
                        call.LineNumber);
                    continue;
                }

                string targetPath = resolution.FullPath;
                if (state.Ancestors.Contains(targetPath))
                {
                    AddDiagnostic(
                        "CallCycle",
                        $"检测到循环调用，已跳过：{call.JobName}",
                        source,
                        call.LineNumber);
                    continue;
                }

                if (depth >= MaxCallDepth)
                {
                    AddDiagnostic(
                        "CallDepthLimit",
                        $"调用层级超过 {MaxCallDepth}，已停止继续追踪：{call.JobName}",
                        source,
                        call.LineNumber);
                    continue;
                }

                ParsedJbi child;
                try
                {
                    child = _catalog.Load(targetPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException)
                {
                    AddDiagnostic(
                        "FileReadFailed",
                        $"子程序无法读取，已跳过：{call.JobName}（{ex.Message}）",
                        source,
                        call.LineNumber);
                    continue;
                }

                ModelInfo model = state.Model ?? DefaultModel;
                var config = new List<CaseDecision>(state.ConfigDecisions);
                if (depth == 0)
                {
                    // The switch directly inside MAIN selects the main car model. Any additional
                    // active switch inside the same branch contributes to the configuration key.
                    if (call.Decisions.Count > 0)
                    {
                        CaseDecision modelDecision = call.Decisions[0];
                        string modelName = DeriveModelName(call.JobName);
                        model = new ModelInfo(
                            modelDecision.Value,
                            modelName,
                            ModelIdentity.MakeKey(modelDecision.Value, modelName),
                            ModelIdentity.MakeDisplayName(modelDecision.Value, modelName));
                        config.AddRange(call.Decisions.Skip(1));
                    }
                }
                else
                {
                    config.AddRange(call.Decisions);
                }

                var childAncestors = new HashSet<string>(state.Ancestors, StringComparer.OrdinalIgnoreCase)
                {
                    targetPath
                };
                var childState = new WalkState(
                    Program: child,
                    FullPath: targetPath,
                    Model: model,
                    ConfigDecisions: config,
                    Chain: state.Chain + " → " + child.FileName,
                    Ancestors: childAncestors);
                Walk(childState, depth + 1, cancellationToken);
            }
        }

        private void AddDiagnostic(string code, string message, string source, int line)
        {
            string key = $"{code}\u001F{source}\u001F{line}\u001F{message}";
            if (!_seenDiagnostics.Add(key)) return;
            _diagnostics.Add(new AnalysisDiagnostic(
                DiagnosticSeverity.Warning,
                code,
                $"{root.Station} / {root.RobotName}：{message}",
                source,
                line));
        }

        private static string DeriveModelName(string jobName)
        {
            string stem = Path.GetFileNameWithoutExtension(jobName);
            Match match = ProgramPrefixRegex.Match(stem);
            if (match.Success) stem = match.Groups[1].Value;
            return string.IsNullOrWhiteSpace(stem) ? "Main" : stem;
        }

        /// <summary>
        /// The car-model SWITCH (I001) selects MAIN_CASE. The nested car-configuration SWITCH
        /// is I003 on these Yaskawa projects; its CASE value is the Config shown by the real
        /// UB workbooks (1,2,4,8… / 50… / 60…). I002 is an outer gripper/drop routing choice
        /// (120/121) and must not split one configuration into two rows. Models that directly
        /// call a single welding path without I003 are assigned to the first configuration (1),
        /// matching the existing UB workbooks (e.g. UB60 T1E).
        /// </summary>
        private static ConfigSelection SelectConfig(IReadOnlyList<CaseDecision> decisions)
        {
            string original = decisions.Count == 0
                ? "默认"
                : string.Join(";", decisions.Select(d => d.ToString()));
            CaseDecision? chosen = decisions.LastOrDefault(d =>
                d.SwitchVariable.Equals("I003", StringComparison.OrdinalIgnoreCase));
            if (chosen is null)
            {
                chosen = decisions.LastOrDefault(d =>
                    !d.SwitchVariable.Equals("I002", StringComparison.OrdinalIgnoreCase) &&
                    !d.SwitchVariable.Equals("I001", StringComparison.OrdinalIgnoreCase));
            }
            int code = 1;
            if (chosen is not null &&
                int.TryParse(chosen.Value.Trim().Trim('"'), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) &&
                parsed >= 0)
            {
                code = parsed;
            }
            return new ConfigSelection(code, code.ToString(CultureInfo.InvariantCulture), original);
        }

        private static readonly ModelInfo DefaultModel = new(
            "0", "主程序", ModelIdentity.MakeKey("0", "主程序"), ModelIdentity.MakeDisplayName("0", "主程序"));

        private sealed record ModelInfo(string MainCase, string Name, string Key, string DisplayName);

        private readonly record struct HitCount(int SpotPerOccurrence, int Occurrences);

        private sealed class Aggregate
        {
            public string ModelMainCase { get; init; } = "";
            public string ModelName { get; init; } = "";
            public string ModelKey { get; init; } = "";
            public string ModelDisplayName { get; init; } = "";
            public string RawConfigKey { get; init; } = "";
            public string OriginalBranch { get; init; } = "";
            public string ExampleChain { get; set; } = "";
            public int TotalSpots { get; set; }
            public Dictionary<string, HitCount> Hits { get; } = new(StringComparer.OrdinalIgnoreCase);
        }

        private sealed record WalkState(
            ParsedJbi Program,
            string FullPath,
            ModelInfo? Model,
            IReadOnlyList<CaseDecision> ConfigDecisions,
            string Chain,
            HashSet<string> Ancestors);

        private sealed record ConfigSelection(int Code, string RawKey, string OriginalBranch);
    }

    private sealed class ProgramCatalog
    {
        private readonly string _root;
        private readonly Dictionary<string, string> _byRelative = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> _byFileName = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ParsedJbi> _cache = new(StringComparer.OrdinalIgnoreCase);

        public ProgramCatalog(string root)
        {
            _root = Path.GetFullPath(root);
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                ReturnSpecialDirectories = false
            };

            foreach (string file in Directory.EnumerateFiles(_root, "*", options))
            {
                if (!string.Equals(Path.GetExtension(file), ".JBI", StringComparison.OrdinalIgnoreCase)) continue;
                string relative = Path.GetRelativePath(_root, file).Replace('\\', '/');
                _byRelative[relative] = file;
                string name = Path.GetFileName(file) ?? "";
                if (!_byFileName.TryGetValue(name, out List<string>? list))
                {
                    list = [];
                    _byFileName[name] = list;
                }
                list.Add(file);
            }
        }

        public ResolveMainResult ResolveMain()
        {
            const string name = "MAIN.JBI";
            if (_byRelative.TryGetValue(name, out string? rootFile))
                return new ResolveMainResult(rootFile, null);

            // MAIN.JBI should be at a robot root. If a caller put it below that root, accept the
            // single unambiguous occurrence rather than silently analyzing a different program.
            if (_byFileName.TryGetValue(name, out List<string>? list) && list.Count == 1)
                return new ResolveMainResult(list[0], null);
            return new ResolveMainResult(null, "找不到可读取的 MAIN.JBI。");
        }

        public ParsedJbi Load(string fullPath)
        {
            string key = Path.GetFullPath(fullPath);
            if (!_cache.TryGetValue(key, out ParsedJbi? parsed))
            {
                parsed = JbiParser.Parse(key);
                _cache[key] = parsed;
            }
            return parsed;
        }

        public CallResolution Resolve(string jobName)
        {
            string key = jobName.Replace('\\', '/');
            if (key.StartsWith("./", StringComparison.Ordinal)) key = key[2..];
            if (key.Contains("../", StringComparison.Ordinal))
                return new CallResolution(null, $"调用的子程序路径不安全，已跳过：{jobName}");
            if (_byRelative.TryGetValue(key, out string? exact))
                return new CallResolution(exact, null);

            // Some backups move helper jobs into subfolders. A unique basename in this robot is
            // accepted; ambiguous basenames are reported instead of guessing.
            string baseName = Path.GetFileName(key) ?? "";
            if (_byFileName.TryGetValue(baseName, out List<string>? list))
            {
                if (list.Count == 1) return new CallResolution(list[0], null);
                return new CallResolution(
                    null,
                    $"子程序名不唯一，已跳过：{jobName}（找到 {list.Count} 个同名文件）");
            }
            return new CallResolution(null, $"找不到被调用的子程序：{jobName}");
        }

        public sealed record ResolveMainResult(string? FullPath, string? Error);

        public sealed record CallResolution(string? FullPath, string? Error);
    }
}
