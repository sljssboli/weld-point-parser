using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using WeldPointChecker.Core.Analysis;
using WeldPointChecker.Core.Excel;
using WeldPointChecker.Core.Ledger;
using WeldPointChecker.Core.Text;
using WeldPointChecker.Core.Workflow;

namespace WeldPointChecker.Core.Pipeline;

/// <summary>End-to-end check pipeline: input → JBI trace → mapping → timestamped workbook and ledger.</summary>
public sealed class CheckService
{
    private readonly Func<DateTimeOffset> _clock;

    public CheckService(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.Now);
    }

    public static string DefaultOutputDirectory
    {
        get
        {
            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (string.IsNullOrWhiteSpace(documents))
                documents = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(documents, "焊点清点台", "核对结果");
        }
    }

    public CheckOutcome Run(
        string inputPath,
        CheckOptions? options = null,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default,
        IProgress<WorkflowSignal>? workflow = null)
    {
        options ??= new CheckOptions();
        DateTimeOffset now = _clock();
        string statePath = options.StatePath ?? LedgerStore.DefaultStatePath;
        var store = new LedgerStore(statePath);
        LedgerState state = store.Load();
        string outputDirectory = Path.GetFullPath(
            options.OutputDirectory ?? state.OutputDirectory ?? DefaultOutputDirectory);
        Directory.CreateDirectory(outputDirectory);

        bool inputIsDirectory = Directory.Exists(inputPath);
        string inputKind = inputIsDirectory
            ? "工程文件夹"
            : Path.GetExtension(inputPath).ToLowerInvariant() switch
            {
                ".zip" => "ZIP 压缩包", ".7z" => "7Z 压缩包", ".rar" => "RAR 压缩包",
                ".jbi" => "JBI 程序", _ => "输入路径"
            };
        string inputName = Path.GetFileName(Path.TrimEndingDirectorySeparator(inputPath));
        if (string.IsNullOrWhiteSpace(inputName)) inputName = inputPath;
        workflow?.Report(new WorkflowSignal(WorkflowStepIds.Receive,
            $"输入：{inputKind}「{inputName}」 · {Path.GetFullPath(inputPath)}"));
        progress?.Report("正在读取机器人工程 …");
        using ResolvedInput resolved = InputResolver.Prepare(inputPath, progress);
        workflow?.Report(new WorkflowSignal(WorkflowStepIds.Receive,
            inputIsDirectory
                ? $"输入：工程文件夹「{inputName}」 · 根目录 {resolved.RootPath}"
                : $"输入：{inputKind}「{inputName}」 · 已备好 {resolved.RootPath}"));
        string lineName = !string.IsNullOrWhiteSpace(options.LineName)
            ? options.LineName.Trim()
            : string.IsNullOrWhiteSpace(resolved.SuggestedLineName)
                ? AppInfo.DefaultLineName
                : resolved.SuggestedLineName;
        var analyzer = new ProjectAnalyzer();
        ProjectAnalysis analysis = analyzer.Analyze(resolved.RootPath, progress, cancellationToken, workflow);
        if (!analysis.AllRows.Any())
        {
            throw new WeldInputException(
                $"已在工程中找到 {analysis.DiscoveredRobotCount} 台机器人，但没有形成任何焊点核对行：沿 MAIN.JBI 的可执行调用链未到达有效的 SVSPOTMOV 焊接程序。\n\n" +
                "请确认拖入的是完整的安川机器人工程，且 MAIN.JBI 中的焊点程序调用未被 COMM 注释。");
        }

        cancellationToken.ThrowIfCancellationRequested();
        ProjectLedger project = ProfileMapper.FindOrCreate(state, analysis, lineName, now);
        ProjectScopeSettings scope = project.Scope ??= new ProjectScopeSettings();
        scope.Normalize();
        ProjectAnalysis scopedAnalysis = ScopeFilter.Apply(analysis, scope);
        workflow?.Report(new WorkflowSignal(WorkflowStepIds.Scope, DescribeScope(project, scope)));
        if (!scopedAnalysis.AllRows.Any())
        {
            throw new WeldInputException(
                "当前“核对范围”开关把所有有效行都排除了。\n\n" +
                "请在窗口右侧至少启用一个主车型，并启用其下至少一个 Config 后再导入工程。");
        }
        var allRuns = ScopeFilter.FilterRuns(project.Runs, project, scope);
        string label = MakeUniqueLabel(project.Runs, now);
        string stamp = now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        (string workbookPath, string auditPath) = MakeUniqueOutputPaths(outputDirectory, lineName, stamp);

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (RobotAnalysis robot in scopedAnalysis.Robots)
        {
            foreach (RawCheckRow row in robot.Rows)
            {
                int lane = int.Parse(row.RawConfigKey, CultureInfo.InvariantCulture);
                string key = RunLedger.CellKey(robot.Station, robot.RobotName, row.ModelKey, lane);
                counts[key] = row.SpotCount;
            }
        }

        var newRun = new RunLedger
        {
            Timestamp = now.ToString("O", CultureInfo.InvariantCulture),
            Label = label,
            OutputPath = workbookPath,
            AuditPath = auditPath,
            SourcePath = Path.GetFullPath(inputPath),
            RowCount = counts.Count,
            Stations = scopedAnalysis.Robots.Select(r => r.Station).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, NaturalStringComparer.Instance).ToList(),
            Robots = scopedAnalysis.Robots.Select(r => r.Station + "/" + r.RobotName).ToList(),
            Counts = counts
        };
        allRuns.Add(newRun);

        workflow?.Report(new WorkflowSignal(WorkflowStepIds.Compose,
            $"正在生成 Excel：{scopedAnalysis.Robots.Count} 台机器人 · {newRun.Counts.Count} 条已启用配置行"));
        var composed = WorkbookComposer.Compose(scopedAnalysis, project, allRuns, lineName, now);
        workflow?.Report(new WorkflowSignal(WorkflowStepIds.Compose,
            $"已生成 {composed.Document.Sheets.Count} 张工作表 · {composed.Statistics.ConfigRowCount} 行 · 新增列 {label}"));
        IReadOnlyList<string> warnings = scopedAnalysis.Diagnostics
            .Select(d => d.Message)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        progress?.Report("正在生成 Excel 核对表并写入时间戳列 …");
        string tempWorkbook = workbookPath + ".writing-" + Guid.NewGuid().ToString("N") + ".tmp";
        string tempAudit = auditPath + ".writing-" + Guid.NewGuid().ToString("N") + ".tmp";
        bool workbookMoved = false, auditMoved = false;
        try
        {
            XlsxWriter.Write(tempWorkbook, composed.Document);
            VerifyWorkbook(tempWorkbook, composed.Document.Sheets.Count, label);
            string workbookHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(tempWorkbook))).ToLowerInvariant();
            string auditJson = BuildAuditJson(scopedAnalysis, project, composed, newRun, label, inputPath, workbookPath,
                workbookHash, lineName, now, outputDirectory);
            File.WriteAllText(tempAudit, auditJson, new UTF8Encoding(false));

            File.Move(tempWorkbook, workbookPath, overwrite: false);
            workbookMoved = true;
            File.Move(tempAudit, auditPath, overwrite: false);
            auditMoved = true;
        }
        catch
        {
            TryDelete(tempWorkbook);
            TryDelete(tempAudit);
            if (workbookMoved) TryDelete(workbookPath);
            if (auditMoved) TryDelete(auditPath);
            throw;
        }

        project.Runs.Add(newRun);
        state.OutputDirectory = outputDirectory;
        state.LastWorkbookPath = workbookPath;
        workflow?.Report(new WorkflowSignal(WorkflowStepIds.Save,
            $"正在保存台账：第 {allRuns.Count} 轮 · {newRun.Counts.Count} 行"));
        try
        {
            store.Save(state);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException(
                "核对表已经写入，但历史台账无法保存，下一次核对将无法沿用本次时间列。\n" + ex.Message, ex);
        }
        workflow?.Report(new WorkflowSignal(WorkflowStepIds.Save,
            $"台账已保存：第 {allRuns.Count} 轮 · {label} · {newRun.Counts.Count} 行"));

        progress?.Report("核对完成");
        return new CheckOutcome
        {
            WorkbookPath = workbookPath,
            AuditPath = auditPath,
            SourcePath = Path.GetFullPath(inputPath),
            LineName = lineName,
            VerifiedAt = now,
            ColumnLabel = label,
            RunNumber = allRuns.Count,
            IsFirstRun = allRuns.Count == 1,
            Statistics = composed.Statistics with { },
            PreviewRows = composed.PreviewRows,
            Warnings = warnings,
            OutputDirectory = outputDirectory
        };
    }

    private static string DescribeScope(ProjectLedger project, ProjectScopeSettings scope)
    {
        var enabledModels = project.Models.Where(m => scope.IsModelEnabled(m.Key))
            .OrderBy(m => m.MainCase, NaturalStringComparer.Instance).ToList();
        string modelCodes = string.Join("、", enabledModels.Select(m => m.MainCase));
        if (modelCodes.Length == 0) modelCodes = "无";
        int totalConfigs = project.Models.Sum(m => m.Configs.Count);
        int enabledConfigs = enabledModels.Sum(m => m.Configs.Count(c => scope.IsConfigEnabled(m.Key, c.RawKey)));
        string disabled = scope.DisabledModels.Count > 0
            ? " · 已关闭主程序号 " + string.Join("、", scope.DisabledModels)
            : "";
        return $"启用主程序号 {modelCodes} · Config {enabledConfigs}/{totalConfigs}{disabled}";
    }

    private static string MakeUniqueLabel(IReadOnlyList<RunLedger> previousRuns, DateTimeOffset now)
    {
        var used = new HashSet<string>(previousRuns.Select(r => r.Label), StringComparer.OrdinalIgnoreCase);
        string label = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        if (used.Contains(label)) label = now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        string baseLabel = label;
        int suffix = 2;
        while (!used.Add(label)) label = $"{baseLabel}_{suffix++}";
        return label;
    }

    private static (string WorkbookPath, string AuditPath) MakeUniqueOutputPaths(
        string outputDirectory, string lineName, string stamp)
    {
        string stem = SafeFileStem(lineName);
        if (!stem.EndsWith("焊点统计表", StringComparison.Ordinal)) stem += "焊点统计表";
        string baseName = $"{stem}_核对_{stamp}";
        int suffix = 1;
        while (true)
        {
            string tail = suffix == 1 ? "" : $"_{suffix}";
            string workbook = Path.Combine(outputDirectory, baseName + tail + ".xlsx");
            string audit = Path.Combine(outputDirectory, "核对明细_" + stamp + tail + ".json");
            if (!File.Exists(workbook) && !File.Exists(audit))
                return (workbook, audit);
            suffix++;
        }
    }

    private static string SafeFileStem(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Length);
        foreach (char c in name.Trim())
            builder.Append(invalid.Contains(c) || char.IsControl(c) ? '_' : c);
        string stem = builder.ToString().Trim().TrimEnd('.');
        return stem.Length == 0 ? AppInfo.DefaultLineName : stem;
    }

    private static void VerifyWorkbook(string path, int expectedSheetCount, string newLabel)
    {
        XlsxSnapshot snapshot = XlsxReader.Read(path);
        if (snapshot.Sheets.Count != expectedSheetCount)
            throw new InvalidOperationException(
                $"核对表写入后的工作表数量不符（预期 {expectedSheetCount}，实际 {snapshot.Sheets.Count}）。");
        foreach (XlsxSheet sheet in snapshot.Sheets)
        {
            if (!sheet.Cells.Values.Contains(newLabel, StringComparer.Ordinal))
                throw new InvalidOperationException($"核对表工作表 {sheet.Name} 未找到本次核对时间戳。");
            if (!sheet.IsProtected)
                throw new InvalidOperationException($"核对表工作表 {sheet.Name} 未启用样表格式保护。");
        }
    }

    private static string BuildAuditJson(
        ProjectAnalysis analysis,
        ProjectLedger project,
        WorkbookComposer.ComposedWorkbook composed,
        RunLedger newRun,
        string label,
        string inputPath,
        string workbookPath,
        string workbookHash,
        string lineName,
        DateTimeOffset now,
        string outputDirectory)
    {
        var mappedRows = analysis.AllRows
            .OrderBy(r => r.Station, NaturalStringComparer.Instance)
            .ThenBy(r => r.Robot, NaturalStringComparer.Instance)
            .ThenBy(r => r.MainCase, NaturalStringComparer.Instance)
            .ThenBy(r => r.RawConfigKey, NaturalStringComparer.Instance)
            .Select(r =>
            {
                ModelGroupLedger? model = project.Models.FirstOrDefault(m => m.Key == r.ModelKey);
                ConfigLaneLedger? config = model?.Configs.FirstOrDefault(c => c.RawKey == r.RawConfigKey);
                return new
                {
                    工作表 = r.Station,
                    Robot = r.Robot,
                    主程序号 = r.MainCase,
                    车型代号 = model?.ModelCode,
                    主车型 = model?.DisplayName ?? $"主程序 {r.ModelKey}",
                    Config = config?.Lane ?? 0,
                    原始分支 = r.OriginalBranch,
                    焊点数量 = r.SpotCount,
                    焊接程序 = r.WeldPrograms.Select(h => new
                    {
                        程序 = h.ProgramName,
                        每次焊点数 = h.SpotCount,
                        出现次数 = h.Occurrences
                    }),
                    示例调用链 = r.ExampleCallChain
                };
            }).ToList();

        var audit = new
        {
            工具 = $"{AppInfo.ProductName} {AppInfo.ProductNameEnglish}",
            版本 = AppInfo.Version,
            产线名称 = lineName,
            核对时间 = now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture),
            本次时间列 = label,
            第几次核对 = newRun is null ? project.Runs.Count : project.Runs.Count + 1,
            工程来源 = Path.GetFullPath(inputPath),
            输出文件夹 = outputDirectory,
            输出核对表 = workbookPath,
            核对表SHA256 = workbookHash,
            统计 = new
            {
                工作表数 = composed.Statistics.StationCount,
                扫描机器人数 = composed.Statistics.ScannedRobotCount,
                写入核对表机器人数 = composed.Statistics.RobotCount,
                未写入核对表机器人数 = composed.Statistics.ScannedRobotCount - composed.Statistics.RobotCount,
                配置核对行 = composed.Statistics.ConfigRowCount,
                本次实配行 = composed.Statistics.ObservedRowCount,
                历史保留行 = composed.Statistics.HistoricalOnlyRowCount,
                焊接程序数 = composed.Statistics.DistinctWeldProgramCount,
                提示条数 = composed.DiagnosticMessageCount,
                提示记录数 = analysis.Diagnostics.Count
            },
            配置映射 = project.Models
                .OrderBy(m => m.MainCase, NaturalStringComparer.Instance)
                .Select(m => new
                {
                    主程序号 = m.MainCase,
                    车型代号 = m.ModelCode,
                    主车型 = m.DisplayName,
                    配置 = m.Configs.OrderBy(c => c.Lane).Select(c => new
                    {
                        编号 = c.Lane,
                        原始分支 = c.RawKey == "1"
                            ? "I003=1 或未配置 I003 时的首个配置"
                            : $"I003={c.RawKey}"
                    })
                }),
            核对行 = mappedRows,
            未写入机器人说明 = analysis.Diagnostics
                .Where(d => d.Code == "RobotSkipped")
                .Select(d => d.Message),
            提示 = analysis.Diagnostics.Select(d => new
            {
                代码 = d.Code,
                信息 = d.Message,
                来源 = d.File,
                行 = d.Line
            })
        };

        return JsonSerializer.Serialize(audit, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }
}
