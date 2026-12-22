using System.Globalization;
using System.Text.RegularExpressions;
using WeldPointChecker.Core.Text;
using WeldPointChecker.Core.Workflow;

namespace WeldPointChecker.Core.Analysis;

/// <summary>
/// Traces every active CALL path starting at MAIN.JBI. Each path accumulates the active
/// configured SWITCH/CASE choices, the reached welding programs, and the configured
/// count-instruction totals.
/// </summary>
public sealed class ProjectAnalyzer
{
    private const int MaxCallDepth = 96;
    private static readonly Regex ProgramPrefixRegex = new(
        @"^P\d+[_\-\s]+(.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Lightweight startup refresh: enumerate the configured main-program variable's choices.</summary>
    public static IReadOnlyList<ScopeModelCandidate> DiscoverModelCatalog(
        string projectRoot,
        string? mainProgramVariable = null,
        StaticAnalysisRules? rules = null)
    {
        IReadOnlyList<RobotRoot> roots = RobotDiscovery.Discover(Path.GetFullPath(projectRoot));
        return ScopeCatalogScanner.Discover(roots, mainProgramVariable, rules);
    }

    public ProjectAnalysis Analyze(
        string projectRoot,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default,
        IProgress<WorkflowSignal>? workflow = null,
        Func<IReadOnlyList<RobotRoot>, ScopeVariableNames>? variableSelector = null,
        Func<IReadOnlyList<RobotRoot>, StaticAnalysisRules>? rulesSelector = null)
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
        ScopeVariableNames variables = (variableSelector?.Invoke(roots) ?? ScopeVariableNames.Default).Normalize();
        StaticAnalysisRules rules = (rulesSelector?.Invoke(roots) ?? StaticAnalysisRules.Default).CloneNormalized();
        string countInstructionLabel = string.Join(" / ", rules.CountInstructions);
        workflow?.Report(new WorkflowSignal(WorkflowStepIds.ParseMain,
            $"变量名：主程序号 {variables.MainProgramVariable} · Config {variables.ConfigVariable} · " +
            $"计数指令 {countInstructionLabel} · 注释前缀 {string.Join(" / ", rules.CommentPrefixes)} · " +
            $"读取 {roots.Count} 个 MAIN.JBI 主程序"));
        var rawRobots = new List<RobotAnalysis>();

        workflow?.Report(new WorkflowSignal(WorkflowStepIds.TraceCalls,
            $"沿 CALL 追踪 {roots.Count} 台机器人的调用链 …"));
        for (int rootIndex = 0; rootIndex < roots.Count; rootIndex++)
        {
            RobotRoot robotRoot = roots[rootIndex];
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report($"正在追踪 {robotRoot.Station} / {robotRoot.RobotName} …");
            workflow?.Report(new WorkflowSignal(WorkflowStepIds.TraceCalls,
                $"正在追踪 {rootIndex + 1}/{roots.Count}：{robotRoot.Station} / {robotRoot.RobotName}"));
            RobotAnalysis result = new RobotTracer(robotRoot, variables, rules).Trace(cancellationToken);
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
            $"{variables.MainProgramVariable} 主程序号 {mainCases} · {variables.ConfigVariable} Config 值 {configCases}" +
            (rawRows.Select(r => r.RawConfigKey).Distinct(StringComparer.Ordinal).Count() > 12 ? "…" : "")));
        int weldPrograms = rawRows.SelectMany(r => r.WeldPrograms)
            .Select(h => h.ProgramName).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        workflow?.Report(new WorkflowSignal(WorkflowStepIds.WeldProgram,
            $"识别到 {weldPrograms} 个含计数指令（{countInstructionLabel}）的焊接程序"));
        workflow?.Report(new WorkflowSignal(WorkflowStepIds.SpotCount,
            $"按计数指令（{countInstructionLabel}）汇总 {rawRows.Count} 条车型 / Config 行"));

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
                : $"{rawRobot.Station} / {rawRobot.RobotName}：沿 MAIN.JBI 未到达含有效计数指令（{countInstructionLabel}）的焊接程序，" +
                  "未写入焊点核对表。" +
                  (missingCount > 0 ? $"另有 {missingCount} 处缺失子程序提示，详见核对明细 JSON。" : "");
            diagnostics.Add(new AnalysisDiagnostic(
                DiagnosticSeverity.Warning,
                "RobotSkipped",
                message));
        }

        progress?.Report(
            $"调用链追踪完成：扫描 {rawRobots.Count} 台机器人，{included.Count} 台形成焊点行，共 {included.Sum(r => r.Rows.Count)} 条配置分支");
        var catalog = ScopeCatalogScanner.Discover(roots, variables.MainProgramVariable, rules)
            .ToDictionary(c => c.ModelKey, StringComparer.Ordinal);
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

    private sealed class RobotTracer(RobotRoot root, ScopeVariableNames variables, StaticAnalysisRules rules)
    {
        private readonly ProgramCatalog _catalog = new(root.RootPath, rules);
        private readonly List<AnalysisDiagnostic> _diagnostics = [];
        private readonly HashSet<string> _seenDiagnostics = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Aggregate> _aggregates = new(StringComparer.Ordinal);
        private readonly Dictionary<TraceCacheKey, TraceSummary> _summaryCache = new(TraceCacheKeyComparer.Instance);
        private readonly List<TraceCollector> _collectors = [];
        private readonly Dictionary<string, HashSet<string>> _reachableCache = new(StringComparer.OrdinalIgnoreCase);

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

            // A diamond-shaped call graph reaches the same subroutine through many distinct
            // paths; re-walking it each time explodes exponentially. A subtree's contribution
            // depends only on the program, the selected main program, the already-selected
            // Config and the current depth, so reuse a computed summary when no outer ancestor
            // can be reached from inside it (otherwise cycle detection would be context-bound).
            if (depth > 0 && state.Model is not null && CanReuseSummary(state, cancellationToken))
            {
                (bool hasExplicitConfig, int configCode) =
                    GetConfigState(state.ConfigDecisions, variables);
                var key = new TraceCacheKey(
                    state.FullPath, state.Model.Key, hasExplicitConfig, configCode);
                if (_summaryCache.TryGetValue(key, out TraceSummary? cached))
                {
                    if (depth + cached.MaxCallSiteRelativeDepth < MaxCallDepth)
                    {
                        ApplySummary(cached, state, depth);
                        return;
                    }
                    MarkCollectorsTruncated();
                    WalkCore(state, depth, cancellationToken);
                    return;
                }

                var collector = new TraceCollector(depth, state.Chain, state.ConfigDecisions.Count);
                _collectors.Add(collector);
                try
                {
                    WalkCore(state, depth, cancellationToken);
                }
                finally
                {
                    _collectors.RemoveAt(_collectors.Count - 1);
                }
                if (!collector.Truncated)
                {
                    collector.Summary.MaxCallSiteRelativeDepth = collector.MaxCallSiteRelativeDepth;
                    _summaryCache[key] = collector.Summary;
                }
                return;
            }

            WalkCore(state, depth, cancellationToken);
        }

        private void WalkCore(WalkState state, int depth, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_collectors.Count > 0)
                ObserveCollectorNode(depth, state.Program.Calls.Count > 0);

            // Record a welding program as soon as it is reached. Its helper calls (Run_Seg,
            // Coll_Req, …) form a tree with many terminal leaves; recording at every leaf would
            // count the same count-instruction block dozens of times. This mirrors upstream
            // trace_weld_jobs, which emits one result whenever a program with count instructions
            // is entered.
            if (state.Program.SpotCount > 0)
            {
                ModelInfo hitModel = state.Model ?? DefaultModel;
                ConfigSelection selectedConfig = SelectConfig(state.ConfigDecisions, variables);
                string hitProgramName = state.Program.FileName;
                bool hitHasCalls = state.Program.Calls.Count > 0;
                AddAggregateHit(hitModel, selectedConfig.RawKey, selectedConfig.OriginalBranch,
                    hitProgramName, state.Program.SpotCount, 1, state.Chain);
                RecordCollectors(hitModel, selectedConfig.RawKey, hitProgramName,
                    state.Program.SpotCount, 1, state.Chain, depth, state.ConfigDecisions, hitHasCalls);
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
                    MarkCollectorsTruncated();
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
                    // The configured main-program variable (I001 by default) selects the main
                    // program number. Any other active decision in the same branch contributes
                    // to the config candidates.
                    int modelDecisionIndex = FindMainDecisionIndex(call.Decisions, variables);
                    if (modelDecisionIndex < 0 &&
                        variables.MainProgramVariable.Equals(
                            ScopeVariableNames.DefaultMainProgramVariable, StringComparison.OrdinalIgnoreCase) &&
                        call.Decisions.Count > 0)
                    {
                        // Historical compatibility for frameworks without I001 in the first
                        // decision chain: the first active decision still selects the model.
                        modelDecisionIndex = 0;
                    }
                    if (modelDecisionIndex >= 0)
                    {
                        CaseDecision modelDecision = call.Decisions[modelDecisionIndex];
                        string modelName = DeriveModelName(call.JobName);
                        model = new ModelInfo(
                            modelDecision.Value,
                            modelName,
                            ModelIdentity.MakeKey(modelDecision.Value, modelName),
                            ModelIdentity.MakeDisplayName(modelDecision.Value, modelName));
                        for (int i = 0; i < call.Decisions.Count; i++)
                            if (i != modelDecisionIndex) config.Add(call.Decisions[i]);
                    }
                    else
                    {
                        config.AddRange(call.Decisions);
                        if (call.Decisions.Count > 0 &&
                            !variables.MainProgramVariable.Equals(
                                ScopeVariableNames.DefaultMainProgramVariable, StringComparison.OrdinalIgnoreCase))
                        {
                            AddDiagnostic(
                                "MainVariableNotFound",
                                $"MAIN 调用 {call.JobName} 的分支条件中未找到主程序号变量 {variables.MainProgramVariable}，按默认主程序记录。",
                                state.Program.FileName,
                                call.LineNumber);
                        }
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

        private bool CanReuseSummary(WalkState state, CancellationToken cancellationToken)
        {
            HashSet<string> reachable = GetReachablePrograms(state.FullPath, cancellationToken);
            foreach (string ancestor in state.Ancestors)
            {
                if (reachable.Contains(ancestor)) return false;
            }
            return true;
        }

        /// <summary>
        /// Transitive call targets of a program. Cached per program; used only to decide whether
        /// a cached subtree summary is safe to reuse (a reachable ancestor makes cycle-skipping
        /// depend on the current path, so that subtree must be walked normally).
        /// </summary>
        private HashSet<string> GetReachablePrograms(string startPath, CancellationToken cancellationToken)
        {
            string cacheKey = Path.GetFullPath(startPath);
            if (_reachableCache.TryGetValue(cacheKey, out HashSet<string>? cached)) return cached;

            var reachable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Stack<string>();
            pending.Push(cacheKey);
            var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string current = pending.Pop();
                if (!expanded.Add(current)) continue;
                ParsedJbi program;
                try
                {
                    program = _catalog.Load(current);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException)
                {
                    continue;
                }
                foreach (JbiCallSite call in program.Calls)
                {
                    ProgramCatalog.CallResolution resolution = _catalog.Resolve(call.JobName);
                    if (resolution.FullPath is null) continue;
                    string target = Path.GetFullPath(resolution.FullPath);
                    reachable.Add(target);
                    if (!expanded.Contains(target)) pending.Push(target);
                }
            }
            _reachableCache[cacheKey] = reachable;
            return reachable;
        }

        private (bool HasExplicitConfig, int ConfigCode) GetConfigState(
            IReadOnlyList<CaseDecision> decisions, ScopeVariableNames variables)
        {
            CaseDecision? chosen = ChooseConfigDecision(decisions, variables);
            bool hasExplicit = chosen is not null &&
                chosen.SwitchVariable.Equals(variables.ConfigVariable, StringComparison.OrdinalIgnoreCase);
            int code = 1;
            if (chosen is not null &&
                int.TryParse(chosen.Value.Trim().Trim('"'), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) &&
                parsed >= 0)
            {
                code = parsed;
            }
            return (hasExplicit, code);
        }

        private void AddAggregateHit(
            ModelInfo model,
            string rawConfigKey,
            string originalBranch,
            string programName,
            int spotPerOccurrence,
            int occurrences,
            string chain)
        {
            string hitAggregateKey = model.Key + "\u001E" + rawConfigKey;
            if (!_aggregates.TryGetValue(hitAggregateKey, out Aggregate? hitAggregate))
            {
                hitAggregate = new Aggregate
                {
                    ModelMainCase = model.MainCase,
                    ModelName = model.Name,
                    ModelKey = model.Key,
                    ModelDisplayName = model.DisplayName,
                    RawConfigKey = rawConfigKey,
                    OriginalBranch = originalBranch,
                    ExampleChain = chain
                };
                _aggregates.Add(hitAggregateKey, hitAggregate);
            }
            hitAggregate.TotalSpots += spotPerOccurrence * occurrences;
            if (string.IsNullOrEmpty(hitAggregate.ExampleChain)) hitAggregate.ExampleChain = chain;
            HitCount oldHit = hitAggregate.Hits.TryGetValue(programName, out HitCount found)
                ? found
                : default;
            hitAggregate.Hits[programName] = new HitCount(
                spotPerOccurrence,
                oldHit.Occurrences + occurrences);
        }

        private void RecordCollectors(
            ModelInfo model,
            string rawConfigKey,
            string programName,
            int spotPerOccurrence,
            int occurrences,
            string chain,
            int absoluteDepth,
            IReadOnlyList<CaseDecision> decisions,
            bool hasCalls)
        {
            for (int i = 0; i < _collectors.Count; i++)
            {
                _collectors[i].Record(
                    model, rawConfigKey, programName, spotPerOccurrence, occurrences,
                    chain, absoluteDepth, decisions, hasCalls);
            }
        }

        private void ObserveCollectorNode(int depth, bool hasCalls)
        {
            for (int i = 0; i < _collectors.Count; i++)
                _collectors[i].ObserveNode(depth, hasCalls);
        }

        private void MarkCollectorsTruncated()
        {
            for (int i = 0; i < _collectors.Count; i++)
                _collectors[i].Truncated = true;
        }

        private void ApplySummary(TraceSummary summary, WalkState state, int depth)
        {
            foreach (TraceEntry entry in summary.Entries)
            {
                ConfigSelection config = SelectConfig(
                    AppendDecisions(state.ConfigDecisions, entry.ConfigDelta), variables);
                string chain = state.Chain + entry.RelativeChain;
                AddAggregateHit(entry.Model, config.RawKey, config.OriginalBranch,
                    entry.ProgramName, entry.SpotPerOccurrence, entry.Occurrences, chain);
                for (int i = 0; i < _collectors.Count; i++)
                {
                    _collectors[i].Replay(entry, config, chain, depth + entry.Depth, entry.HasCalls);
                }
            }
        }

        private static IReadOnlyList<CaseDecision> AppendDecisions(
            IReadOnlyList<CaseDecision> existing, IReadOnlyList<CaseDecision> added)
        {
            if (added.Count == 0) return existing;
            if (existing.Count == 0) return added;
            var merged = new List<CaseDecision>(existing.Count + added.Count);
            merged.AddRange(existing);
            merged.AddRange(added);
            return merged;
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

        private static int FindMainDecisionIndex(
            IReadOnlyList<CaseDecision> decisions, ScopeVariableNames variables)
        {
            for (int i = decisions.Count - 1; i >= 0; i--)
            {
                if (decisions[i].SwitchVariable.Equals(
                        variables.MainProgramVariable, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return -1;
        }

        /// <summary>
        /// The configured main-program variable (I001 by default) selects MAIN_CASE. The
        /// configured Config variable (I003 by default) supplies Config's CASE value. I002 is
        /// an outer gripper/drop routing choice (120/121) and must not split one configuration
        /// into two rows. With the default Config variable, a model that directly calls a
        /// single welding path without I003 is still assigned to Config 1; a custom Config
        /// variable is read strictly by its configured name.
        /// </summary>
        private static ConfigSelection SelectConfig(
            IReadOnlyList<CaseDecision> decisions, ScopeVariableNames variables)
        {
            string original = decisions.Count == 0
                ? "默认"
                : string.Join(";", decisions.Select(d => d.ToString()));
            CaseDecision? chosen = ChooseConfigDecision(decisions, variables);
            int code = 1;
            if (chosen is not null &&
                int.TryParse(chosen.Value.Trim().Trim('"'), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) &&
                parsed >= 0)
            {
                code = parsed;
            }
            return new ConfigSelection(code, code.ToString(CultureInfo.InvariantCulture), original);
        }

        private static CaseDecision? ChooseConfigDecision(
            IReadOnlyList<CaseDecision> decisions, ScopeVariableNames variables)
        {
            CaseDecision? chosen = decisions.LastOrDefault(d =>
                d.SwitchVariable.Equals(variables.ConfigVariable, StringComparison.OrdinalIgnoreCase));
            if (chosen is null &&
                variables.ConfigVariable.Equals(
                    ScopeVariableNames.DefaultConfigVariable, StringComparison.OrdinalIgnoreCase))
            {
                chosen = decisions.LastOrDefault(d =>
                    !d.SwitchVariable.Equals("I002", StringComparison.OrdinalIgnoreCase) &&
                    !d.SwitchVariable.Equals(variables.MainProgramVariable, StringComparison.OrdinalIgnoreCase));
            }
            return chosen;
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

        /// <summary>One welding-program hit inside a cached subtree summary.</summary>
        private sealed class TraceEntry
        {
            public ModelInfo Model { get; init; } = DefaultModel;
            public string ProgramName { get; init; } = "";
            public int SpotPerOccurrence { get; init; }
            public int Occurrences { get; set; }
            public string RelativeChain { get; set; } = "";
            public int Depth { get; set; }
            public bool HasCalls { get; set; }
            /// <summary>Decisions contributed by call sites inside the summary subtree.</summary>
            public IReadOnlyList<CaseDecision> ConfigDelta { get; set; } = Array.Empty<CaseDecision>();
        }

        private sealed class TraceSummary
        {
            private readonly Dictionary<string, TraceEntry> _byKey = new(StringComparer.Ordinal);

            public List<TraceEntry> Entries { get; } = [];
            /// <summary>Deepest reached call site relative to the summary root (0 = root itself).</summary>
            public int MaxCallSiteRelativeDepth { get; set; }

            public TraceEntry GetOrAdd(string key, TraceEntry template)
            {
                if (_byKey.TryGetValue(key, out TraceEntry? existing)) return existing;
                _byKey[key] = template;
                Entries.Add(template);
                return template;
            }
        }

        /// <summary>
        /// Accumulates the contribution of one subtree while it is being walked. The summary can
        /// be replayed later at other call sites; nested summaries propagate into all enclosing
        /// collectors instead of being re-walked.
        /// </summary>
        private sealed class TraceCollector(int rootDepth, string rootChain, int rootDecisionCount)
        {
            private readonly Dictionary<string, TraceEntry> _replayIndex = new(StringComparer.Ordinal);
            private readonly Dictionary<string, TraceEntry> _ownIndex = new(StringComparer.Ordinal);

            public TraceSummary Summary { get; } = new();
            public bool Truncated { get; set; }
            public int MaxCallSiteRelativeDepth { get; private set; }

            public void ObserveNode(int depth, bool hasCalls)
            {
                if (!hasCalls) return;
                int relative = depth - rootDepth;
                if (relative > MaxCallSiteRelativeDepth) MaxCallSiteRelativeDepth = relative;
            }

            public void Record(
                ModelInfo model,
                string rawConfigKey,
                string programName,
                int spotPerOccurrence,
                int occurrences,
                string chain,
                int absoluteDepth,
                IReadOnlyList<CaseDecision> decisions,
                bool hasCalls)
            {
                int depth = absoluteDepth - rootDepth;
                string key = model.Key + "\u001E" + rawConfigKey + "\u001E" + programName;
                if (_ownIndex.TryGetValue(key, out TraceEntry? existing))
                {
                    existing.Occurrences += occurrences;
                    existing.HasCalls |= hasCalls;
                    return;
                }
                if (_replayIndex.TryGetValue(key, out TraceEntry? replayed))
                {
                    replayed.Occurrences += occurrences;
                    replayed.HasCalls |= hasCalls;
                    return;
                }
                IReadOnlyList<CaseDecision> configDelta = decisions.Count > rootDecisionCount
                    ? decisions.Skip(rootDecisionCount).ToArray()
                    : Array.Empty<CaseDecision>();
                var entry = new TraceEntry
                {
                    Model = model,
                    ProgramName = programName,
                    SpotPerOccurrence = spotPerOccurrence,
                    Occurrences = occurrences,
                    RelativeChain = chain.Length > rootChain.Length ? chain[rootChain.Length..] : "",
                    Depth = depth,
                    HasCalls = hasCalls,
                    ConfigDelta = configDelta
                };
                Summary.GetOrAdd(key, entry);
                _ownIndex[key] = entry;
            }

            public void Replay(TraceEntry source, ConfigSelection config, string chain, int absoluteDepth, bool hasCalls)
            {
                string key = source.Model.Key + "\u001E" + config.RawKey + "\u001E" + source.ProgramName;
                TraceEntry? existing = null;
                if (_ownIndex.TryGetValue(key, out TraceEntry? owned))
                    existing = owned;
                else if (_replayIndex.TryGetValue(key, out TraceEntry? replayed))
                    existing = replayed;

                if (existing is not null)
                {
                    existing.Occurrences += source.Occurrences;
                }
                else
                {
                    var entry = new TraceEntry
                    {
                        Model = source.Model,
                        ProgramName = source.ProgramName,
                        SpotPerOccurrence = source.SpotPerOccurrence,
                        Occurrences = source.Occurrences,
                        RelativeChain = source.RelativeChain,
                        Depth = absoluteDepth - rootDepth,
                        HasCalls = source.HasCalls,
                        ConfigDelta = source.ConfigDelta
                    };
                    Summary.GetOrAdd(key, entry);
                    _replayIndex[key] = entry;
                }
                if (hasCalls)
                    MaxCallSiteRelativeDepth = Math.Max(MaxCallSiteRelativeDepth, absoluteDepth - rootDepth);
            }
        }

        private sealed record TraceCacheKey(
            string FullPath, string ModelKey, bool HasExplicitConfig, int ConfigCode);

        private sealed class TraceCacheKeyComparer : IEqualityComparer<TraceCacheKey>
        {
            public static readonly TraceCacheKeyComparer Instance = new();

            public bool Equals(TraceCacheKey? x, TraceCacheKey? y) =>
                x is not null && y is not null &&
                string.Equals(x.FullPath, y.FullPath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(x.ModelKey, y.ModelKey, StringComparison.Ordinal) &&
                x.HasExplicitConfig == y.HasExplicitConfig &&
                x.ConfigCode == y.ConfigCode;

            public int GetHashCode(TraceCacheKey obj) => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.FullPath),
                obj.ModelKey,
                obj.HasExplicitConfig,
                obj.ConfigCode);
        }
    }

    private sealed class ProgramCatalog
    {
        private readonly string _root;
        private readonly StaticAnalysisRules _rules;
        private readonly Dictionary<string, string> _byRelative = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> _byFileName = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ParsedJbi> _cache = new(StringComparer.OrdinalIgnoreCase);

        public ProgramCatalog(string root, StaticAnalysisRules rules)
        {
            _root = Path.GetFullPath(root);
            _rules = rules;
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
                parsed = JbiParser.Parse(key, _rules);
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
