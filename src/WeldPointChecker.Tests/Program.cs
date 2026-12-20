using System.Globalization;
using System.IO.Compression;
using System.Text;
using WeldPointChecker.Core;
using WeldPointChecker.Core.Analysis;
using WeldPointChecker.Core.Excel;
using WeldPointChecker.Core.Ledger;
using WeldPointChecker.Core.Pipeline;
using WeldPointChecker.Core.Text;
using WeldPointChecker.Core.Workflow;

namespace WeldPointChecker.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;
    private static string _repoRoot = "";

    private static int Main()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        _repoRoot = FindRepoRoot();
        Console.WriteLine("repo: " + _repoRoot);

        (string Name, Action Body)[] tests =
        [
            ("自然排序：数字段按数值比较", TestNaturalOrder),
            ("JBI 解析：GBK、SWITCH/CASE、COMM/注释与嵌套分支", TestParserEdgeCases),
            ("工程发现：站名与机器人分组", TestDiscovery),
            ("上游样例：16 个配置分支与焊点数", TestUpstreamFixture),
            ("UB 真实命名规范：I003 Config、I002 路由忽略、车型归并", TestUbConventions),
            ("核对流程：样表格式、仅列实际配置、同日起追加列、变更留痕", TestPipelineHistory),
            ("ZIP 输入与错误输入提示", TestZipAndInvalidInput),
            ("工作流状态机：阶段事件、失败定位、定义保存与手动调整", TestWorkflowStateMachine),
            ("核对范围开关：主程序号/Config 手动关闭、车型代号手填、输出过滤与重开恢复", TestScopeSwitches)
        ];

        foreach ((string name, Action body) in tests)
        {
            try
            {
                body();
                _passed++;
                Console.WriteLine("  PASS  " + name);
            }
            catch (Exception ex)
            {
                _failed++;
                Console.WriteLine("  FAIL  " + name);
                Console.WriteLine("        " + ex.GetType().Name + ": " + ex.Message);
                Console.WriteLine(ex.StackTrace);
            }
        }

        Console.WriteLine();
        Console.WriteLine($"RESULT passed={_passed} failed={_failed}");
        return _failed == 0 ? 0 : 1;
    }

    private static void TestNaturalOrder()
    {
        var values = new[] { "FE100", "FE020", "FE030", "FE20", "FE020_R02", "FE020_R01" };
        string[] sorted = values.OrderBy(v => v, NaturalStringComparer.Instance).ToArray();
        AssertSequence(["FE020", "FE20", "FE020_R01", "FE020_R02", "FE030", "FE100"], sorted);
    }

    private static void TestParserEdgeCases()
    {
        using var scope = new TempScope("parser");
        string file = Path.Combine(scope.Path, "TEST.JBI");
        string text = string.Join("\r\n",
        [
            "/JOB",
            "///NAME TEST",
            "NOP",
            "SWITCH I001 CASE 4",
            "  ' CALL JOB:COMMENTED",
            "  COMM CALL JOB:DISABLED",
            "  CALL JOB:ChildA",
            "  SVSPOTMOV",
            "CASE 5",
            "  CALL \"Child B\"",
            "  SVSPOTMOV",
            "  SWITCH I002",
            "    CASE 3",
            "      CALL JOB:ChildA",
            "    DEFAULT",
            "      CALL JOB:ChildA",
            "    ENDSWITCH",
            "ENDSWITCH",
            "COMMENTED",
            "' COMMENTED",
            "  SVSPOTMOV"
        ]);
        File.WriteAllText(file, text, Encoding.GetEncoding(936));
        ParsedJbi parsed = JbiParser.Parse(file);
        AssertEqual(3, parsed.SpotCount, "only active SVSPOTMOV lines should count");
        AssertEqual(4, parsed.Calls.Count, "active CALL count");
        AssertEqual("ChildA.JBI", parsed.Calls[0].JobName, "call target");
        AssertEqual("I001=4", string.Join(";", parsed.Calls[0].Decisions), "first branch decisions");
        AssertEqual("Child B.JBI", parsed.Calls[1].JobName, "quoted job name");
        AssertEqual("I001=5", string.Join(";", parsed.Calls[1].Decisions), "second branch decisions");
        AssertEqual("I001=5;I002=3", string.Join(";", parsed.Calls[2].Decisions), "nested branch decisions");
        AssertEqual("I001=5", string.Join(";", parsed.Calls[3].Decisions), "DEFAULT does not invent a CASE value");
    }

    private static void TestDiscovery()
    {
        using var scope = new TempScope("discovery");
        string stationDir = Path.Combine(scope.Path, "Robot", "FE020");
        string r01 = Path.Combine(stationDir, "R01");
        string r02 = Path.Combine(stationDir, "FE020_R02");
        string flat = Path.Combine(scope.Path, "Robot", "UB10R1");
        Directory.CreateDirectory(r01);
        Directory.CreateDirectory(r02);
        Directory.CreateDirectory(flat);
        File.WriteAllText(Path.Combine(r01, "MAIN.JBI"), "NOP", Encoding.ASCII);
        File.WriteAllText(Path.Combine(r02, "MAIN.JBI"), "NOP", Encoding.ASCII);
        File.WriteAllText(Path.Combine(flat, "MAIN.JBI"), "NOP", Encoding.ASCII);
        IReadOnlyList<RobotRoot> roots = RobotDiscovery.Discover(scope.Path);
        AssertEqual(3, roots.Count, "robot count");
        AssertEqual("FE020", roots[0].Station, "station name");
        AssertEqual("FE020_R01", roots[0].RobotName, "short R01 name normalized");
        AssertEqual("FE020_R02", roots[1].RobotName, "explicit station robot name");
        AssertEqual("UB10", roots[2].Station, "flat UB robot station");
        AssertEqual("UB10_R01", roots[2].RobotName, "flat UB robot canonical name");
    }

    private static void TestUpstreamFixture()
    {
        string upstream = Path.Combine(_repoRoot, "upstream");
        ProjectAnalysis analysis = new ProjectAnalyzer().Analyze(upstream);
        AssertEqual(1, analysis.Robots.Count, "one robot fixture");
        AssertEqual(0, analysis.Diagnostics.Count, "no unresolved calls");
        RobotAnalysis robot = analysis.Robots[0];
        AssertEqual("UB10", robot.Station, "station");
        AssertEqual("UB10_R01", robot.RobotName, "robot");
        AssertEqual(16, robot.Rows.Count, "configuration rows");

        var byModel = robot.Rows.GroupBy(r => r.ModelDisplayName).ToDictionary(g => g.Key, g => g.ToList());
        AssertSequence(["4(T1E)", "5(T1E24FL)", "6(T1TP)"], byModel.Keys.OrderBy(k => k).ToArray());
        AssertEqual(7, byModel["4(T1E)"].Count, "T1E configs");
        AssertEqual(5, byModel["5(T1E24FL)"].Count, "T1E24FL configs");
        AssertEqual(4, byModel["6(T1TP)"].Count, "T1TP configs");
        AssertTrue(byModel["4(T1E)"].All(r => r.SpotCount == 11), "all T1E configs = 11");
        AssertTrue(byModel["5(T1E24FL)"].All(r => r.SpotCount == 8), "all T1E24FL configs = 8");
        AssertEqual(8, byModel["6(T1TP)"].Single(r => r.RawConfigKey == "60").SpotCount, "T1TP ICE L = 8");
        AssertEqual(8, byModel["6(T1TP)"].Single(r => r.RawConfigKey == "61").SpotCount, "T1TP ICE R = 8");
        AssertEqual(7, byModel["6(T1TP)"].Single(r => r.RawConfigKey == "62").SpotCount, "T1TP PHEV L = 7");
        AssertEqual(7, byModel["6(T1TP)"].Single(r => r.RawConfigKey == "63").SpotCount, "T1TP PHEV R = 7");
    }

    private static void TestPipelineHistory()
    {
        using var scope = new TempScope("pipeline");
        string project = CreateSyntheticProject(scope.Path,
            ("FE020_R01", false), ("FE020_R02", false), ("FE030_R01", true));
        string output = Path.Combine(scope.Path, "out");
        string statePath = Path.Combine(scope.Path, "state.json");
        var times = new Queue<DateTimeOffset>(
        [
            Offset(2026, 12, 19, 10, 45, 1),
            Offset(2026, 12, 19, 10, 46, 2),
            Offset(2026, 12, 19, 10, 47, 3)
        ]);
        var service = new CheckService(() => times.Dequeue());
        var options = new CheckOptions { OutputDirectory = output, StatePath = statePath, LineName = "机舱PLC18" };

        CheckOutcome first = service.Run(project, options);
        AssertEqual(1, first.RunNumber, "first run number");
        AssertEqual("20261219", first.ColumnLabel, "first column label");
        AssertTrue(first.WorkbookPath.EndsWith("_核对_20261219_104501.xlsx", StringComparison.Ordinal), "timestamped filename");
        AssertEqual(2, first.Statistics.StationCount, "stations");
        AssertEqual(3, first.Statistics.RobotCount, "robots");
        AssertEqual(3, first.Statistics.ScannedRobotCount, "scanned robots");
        AssertEqual(46, first.Statistics.ConfigRowCount, "config rows (FE030 has no PHEV rows)");
        AssertEqual(46, first.Statistics.ObservedRowCount, "observed rows");
        AssertEqual(0, first.Statistics.HistoricalOnlyRowCount, "no historical-only rows");
        AssertEqual(20, first.Statistics.DistinctWeldProgramCount, "distinct weld programs");
        AssertEqual(46, first.PreviewRows.Count, "preview lists actual rows only");
        AssertTrue(File.Exists(first.AuditPath), "audit sidecar");

        XlsxSnapshot firstBook = XlsxReader.Read(first.WorkbookPath);
        AssertSequence(["FE020", "FE030"], firstBook.Sheets.Select(s => s.Name).ToArray());
        XlsxSheet fe020 = firstBook.FindSheet("FE020")!;
        AssertEqual("Robot", fe020.Get("A1"), "A1");
        AssertEqual("主车型", fe020.Get("B1"), "B1");
        AssertEqual("Config", fe020.Get("C1"), "C1");
        AssertEqual("时间", fe020.Get("D1"), "D1");
        AssertEqual("20261219", fe020.Get("D2"), "date header");
        AssertEqual("焊点数量", fe020.Get("D3"), "count header");
        AssertEqual("FE020_R01", fe020.Get("A4"), "first robot");
        AssertEqual("主程序 4", fe020.Get("B4"), "first program number before engineer enters a model code");
        AssertEqual("1", fe020.Get("C4"), "first config");
        AssertEqual("11", fe020.Get("D4"), "first count");
        AssertEqual("主程序 5", fe020.Get("B11"), "program 5 block");
        AssertEqual("50", fe020.Get("C11"), "first T1E24FL config uses real I003 CASE value");
        AssertEqual("主程序 6", fe020.Get("B16"), "program 6 block");
        AssertEqual("7", fe020.Get("D19"), "T1TP PHEV count");
        AssertEqual("FE020_R02", fe020.Get("A20"), "second robot");
        AssertEqual("7", fe020.Get("D35"), "second robot last count");
        AssertEqual(WorkbookDocument.FooterText, fe020.Get("A37"), "footer");
        AssertTrue(fe020.MergedRanges.Contains("A4:A19"), "robot merge");
        AssertTrue(fe020.MergedRanges.Contains("A20:A35"), "second robot merge");
        AssertTrue(fe020.MergedRanges.Contains("B4:B10"), "T1E merge");
        AssertTrue(fe020.IsProtected, "sample-style sheet protection");
        AssertTrue(!fe020.MergedRanges.Contains("D1:E1"), "single timestamp has no bogus double-column merge");

        XlsxSheet fe030 = firstBook.FindSheet("FE030")!;
        AssertEqual("FE030_R01", fe030.Get("A4"), "single robot");
        AssertEqual("8", fe030.Get("D16"), "T1TP ICE config still has a count");
        AssertTrue(fe030.Get("D18") is null, "absent PHEV branches are not invented as rows");
        AssertTrue(fe030.Get("D19") is null, "row 19 is gone with the absent branch");
        AssertEqual(WorkbookDocument.FooterText, fe030.Get("A19"), "single-robot footer row after compact layout");
        AssertEqual("8", fe030.Get("D17"), "T1TP ICE R config");
        AssertTrue(!first.PreviewRows.Any(r => r.Station == "FE030" && r.Config is 62 or 63),
            "preview contains only configurations present on the robot");

        CheckOutcome second = service.Run(project, options);
        AssertEqual(2, second.RunNumber, "second run number");
        AssertEqual("20261219_104602", second.ColumnLabel, "same-day column label gets time suffix");
        AssertTrue(second.WorkbookPath.EndsWith("_核对_20261219_104602.xlsx", StringComparison.Ordinal), "second timestamped filename");
        AssertTrue(File.Exists(first.WorkbookPath), "previous snapshot remains untouched");

        XlsxSnapshot secondBook = XlsxReader.Read(second.WorkbookPath);
        XlsxSheet secondFe020 = secondBook.FindSheet("FE020")!;
        AssertEqual("20261219", secondFe020.Get("D2"), "old timestamp kept");
        AssertEqual("20261219_104602", secondFe020.Get("E2"), "new timestamp appended");
        AssertEqual("11", secondFe020.Get("D4"), "old history value kept");
        AssertEqual("11", secondFe020.Get("E4"), "new history value written");
        AssertEqual("焊点数量", secondFe020.Get("E3"), "new column header");
        AssertTrue(secondFe020.MergedRanges.Contains("D1:E1"), "date header spans both runs");
        AssertEqual(WorkbookDocument.FooterText, secondFe020.Get("A37"), "footer unchanged after append");

        // Simulate a firmware change in one robot only: one T1E24FL-EHY program gains one weld point.
        string changedProgram = Path.Combine(project, "FE020_R01", "TIE24FL-EHY_UB10_R01.JBI");
        File.AppendAllText(changedProgram, "\r\nSVSPOTMOV\r\n", Encoding.ASCII);

        CheckOutcome third = service.Run(project, options);
        AssertEqual(3, third.RunNumber, "third run number");
        AssertEqual("20261219_104703", third.ColumnLabel, "third label");
        XlsxSnapshot thirdBook = XlsxReader.Read(third.WorkbookPath);
        XlsxSheet thirdFe020 = thirdBook.FindSheet("FE020")!;
        AssertEqual("20261219", thirdFe020.Get("D2"), "run1 header kept");
        AssertEqual("20261219_104602", thirdFe020.Get("E2"), "run2 header kept");
        AssertEqual("20261219_104703", thirdFe020.Get("F2"), "run3 header appended");
        AssertEqual("焊点数量", thirdFe020.Get("F3"), "run3 header row");
        AssertEqual("8", thirdFe020.Get("D13"), "old value before code change");
        AssertEqual("8", thirdFe020.Get("E13"), "history from run2");
        AssertEqual("9", thirdFe020.Get("F13"), "changed T1E24FL-EHY lane");
        AssertEqual("8", thirdFe020.Get("F14"), "unrelated lane unchanged");
        AssertEqual("8", thirdFe020.Get("F29"), "same raw config on other robot unchanged");
        AssertEqual("7", thirdFe020.Get("F34"), "fully observed robot keeps its PHEV count");
        XlsxSheet thirdFe030 = thirdBook.FindSheet("FE030")!;
        AssertTrue(thirdFe030.Get("D18") is null, "missing branch still has no invented row in run1 column");
        AssertTrue(thirdFe030.Get("F18") is null, "missing branch still has no invented row in run3 column");
        AssertEqual(WorkbookDocument.FooterText, thirdFe030.Get("A19"), "single-robot footer after history append");
        AssertTrue(thirdFe020.MergedRanges.Contains("D1:F1"), "three-run date header merge");
        AssertTrue(third.PreviewRows.Single(r => r.Station == "FE020" && r.Robot == "FE020_R01" && r.Config == 52).Count == 9,
            "preview reflects current run, not history");
    }

    private static void TestUbConventions()
    {
        using var scope = new TempScope("ub-conventions");
        string root = Path.Combine(scope.Path, "UB");
        string r1 = Path.Combine(root, "UB10R1");
        string r2 = Path.Combine(root, "UB10R2");
        Directory.CreateDirectory(r1);
        Directory.CreateDirectory(r2);

        File.WriteAllText(Path.Combine(r1, "MAIN.JBI"),
            "NOP\r\nSWITCH I001 CASE 4\r\n CALL JOB:P04_T1E-NEW\r\nENDSWITCH\r\n", Encoding.ASCII);
        File.WriteAllText(Path.Combine(r1, "P04_T1E-NEW.JBI"),
            "NOP\r\nSWITCH I002 CASE 120\r\n CALL JOB:CONFIG\r\nCASE 121\r\n CALL JOB:NOWELD\r\nENDSWITCH\r\n",
            Encoding.ASCII);
        File.WriteAllText(Path.Combine(r1, "CONFIG.JBI"),
            "SWITCH I003 CASE 1\r\n CALL JOB:W1\r\nCASE 2\r\n CALL JOB:W1\r\nCASE 8\r\n CALL JOB:W1\r\nENDSWITCH\r\n",
            Encoding.ASCII);
        File.WriteAllText(Path.Combine(r1, "NOWELD.JBI"), "NOP\r\n", Encoding.ASCII);
        File.WriteAllText(Path.Combine(r1, "W1.JBI"),
            "SVSPOTMOV\r\nSVSPOTMOV\r\nSVSPOTMOV\r\n", Encoding.ASCII);

        File.WriteAllText(Path.Combine(r2, "MAIN.JBI"),
            "SWITCH I001 CASE 4\r\n CALL JOB:P04_T1E\r\nENDSWITCH\r\n", Encoding.ASCII);
        File.WriteAllText(Path.Combine(r2, "P04_T1E.JBI"), "CALL JOB:CONFIG2\r\n", Encoding.ASCII);
        File.WriteAllText(Path.Combine(r2, "CONFIG2.JBI"),
            "SWITCH I003 CASE 1\r\n CALL JOB:W2\r\nCASE 64\r\n CALL JOB:W2\r\nENDSWITCH\r\n",
            Encoding.ASCII);
        File.WriteAllText(Path.Combine(r2, "W2.JBI"), "SVSPOTMOV\r\nSVSPOTMOV\r\n", Encoding.ASCII);

        ProjectAnalysis analysis = new ProjectAnalyzer().Analyze(root);
        AssertEqual(2, analysis.DiscoveredRobotCount, "two UB robots discovered");
        AssertEqual(2, analysis.Robots.Count, "both robots have welding rows");
        AssertTrue(analysis.Robots.All(r => r.Station == "UB10"), "flat UB robots share station sheet");
        AssertSequence(["UB10_R01", "UB10_R02"], analysis.Robots.Select(r => r.RobotName).ToArray());
        AssertEqual(0, analysis.Diagnostics.Count, "no missing jobs");

        RobotAnalysis first = analysis.Robots.Single(r => r.RobotName == "UB10_R01");
        RobotAnalysis second = analysis.Robots.Single(r => r.RobotName == "UB10_R02");
        AssertTrue(first.Rows.All(r => r.ModelDisplayName == "4(T1E)"), "P04_T1E-NEW merged into canonical T1E group");
        AssertSequence(["1", "2", "8"], first.Rows.Select(r => r.RawConfigKey).ToArray());
        AssertSequence(["1", "64"], second.Rows.Select(r => r.RawConfigKey).ToArray());
        AssertTrue(first.Rows.All(r => r.SpotCount == 3), "R01 each config = 3");
        AssertTrue(second.Rows.All(r => r.SpotCount == 2), "R02 each config = 2");
        AssertEqual("I002=120;I003=1", first.Rows.Single(r => r.RawConfigKey == "1").OriginalBranch,
            "I002 is retained for audit but is not part of Config");

        string output = Path.Combine(scope.Path, "out");
        string state = Path.Combine(scope.Path, "state.json");
        CheckOutcome outcome = new CheckService(() => Offset(2026, 12, 19, 13, 0, 0)).Run(
            root, new CheckOptions { OutputDirectory = output, StatePath = state });
        AssertEqual("UB", outcome.LineName, "line name inferred from UB folder");
        AssertTrue(Path.GetFileName(outcome.WorkbookPath).StartsWith("UB焊点统计表_核对_20261219_130000", StringComparison.Ordinal),
            "UB workbook filename");
        AssertEqual(1, outcome.Statistics.StationCount, "one UB10 sheet");
        AssertEqual(2, outcome.Statistics.RobotCount, "two included robots");
        AssertEqual(2, outcome.Statistics.ScannedRobotCount, "two scanned robots");
        AssertEqual(5, outcome.Statistics.ConfigRowCount, "only the 3 + 2 configurations present on the two robots");
        AssertEqual(5, outcome.Statistics.ObservedRowCount, "5 observed robot/config pairs");
        AssertEqual(0, outcome.Statistics.HistoricalOnlyRowCount, "first run has no historical-only rows");

        XlsxSnapshot book = XlsxReader.Read(outcome.WorkbookPath);
        AssertSequence(["UB10"], book.Sheets.Select(s => s.Name).ToArray());
        XlsxSheet sheet = book.Sheets[0];
        AssertEqual("UB10_R01", sheet.Get("A4"), "canonical first robot name");
        AssertSequence(["1", "2", "8"], new[] { 4, 5, 6 }.Select(r => sheet.Get($"C{r}")!).ToArray());
        AssertSequence(["3", "3", "3"], new[] { "D4", "D5", "D6" }.Select(c => sheet.Get(c)!).ToArray());
        AssertEqual("UB10_R02", sheet.Get("A7"), "second robot starts at row 7");
        AssertSequence(["1", "64"], new[] { 7, 8 }.Select(r => sheet.Get($"C{r}")!).ToArray());
        AssertSequence(["2", "2"], new[] { "D7", "D8" }.Select(c => sheet.Get(c)!).ToArray());
        AssertEqual("3", sheet.Get("D4"), "D4 count");
        AssertEqual("64", sheet.Get("C8"), "R02 Config 64 uses the real I003 value as its row key");
        AssertEqual(WorkbookDocument.FooterText, sheet.Get("A10"), "footer");
        AssertTrue(sheet.MergedRanges.Contains("A4:A6") && sheet.MergedRanges.Contains("A7:A8"), "robot merges");
        AssertTrue(sheet.MergedRanges.Contains("B4:B6") && sheet.MergedRanges.Contains("B7:B8"), "model merges");
    }

    private static void TestWorkflowStateMachine()
    {
        using var scope = new TempScope("workflow");
        string workflowPath = Path.Combine(scope.Path, "workflow.json");
        var store = new WorkflowStore(workflowPath);
        WorkflowDefinition definition = store.Load();
        AssertEqual(WorkflowStepIds.All.Length, definition.Steps.Count, "default workflow step count");
        AssertSequence(WorkflowStepIds.All, definition.Steps.Select(s => s.Id));

        // Manual edits: rename, hide, reorder and persist.
        definition.Steps.First(s => s.Id == WorkflowStepIds.Receive).Label = "导入项目";
        definition.Steps.First(s => s.Id == WorkflowStepIds.TraceCalls).Visible = false;
        WorkflowStepDefinition traceStep = definition.Steps.First(s => s.Id == WorkflowStepIds.TraceCalls);
        definition.Steps.Remove(traceStep);
        definition.Steps.Insert(0, traceStep);
        store.Save(definition);
        WorkflowDefinition reloaded = new WorkflowStore(workflowPath).Load();
        AssertEqual(WorkflowStepIds.TraceCalls, reloaded.Steps[0].Id, "reordered first step");
        AssertEqual("导入项目", reloaded.Steps.First(s => s.Id == WorkflowStepIds.Receive).Label, "renamed label");
        AssertTrue(!reloaded.Steps.First(s => s.Id == WorkflowStepIds.TraceCalls).Visible, "hidden flag persists");

        // Damaged/partial hand-edited JSON must still expose every built-in state.
        File.WriteAllText(workflowPath,
            "{\"schemaVersion\":1,\"steps\":[{\"id\":\"save\",\"label\":\"落账\",\"description\":\"\",\"visible\":true}]}");
        WorkflowDefinition repaired = new WorkflowStore(workflowPath).Load();
        AssertEqual(WorkflowStepIds.All.Length, repaired.Steps.Count, "missing built-in steps restored");
        AssertEqual("落账", repaired.Steps.First(s => s.Id == WorkflowStepIds.Save).Label, "kept custom label through v1 migration");
        AssertTrue(repaired.Steps.Any(s => s.Id == WorkflowStepIds.Receive && s.Label == "接收工程"), "default appended");

        // The real checker must emit the running states in the same order the UI animates.
        string project = CreateSyntheticProject(scope.Path, ("FE020_R01", false));
        var signals = new List<WorkflowSignal>();
        CheckOutcome outcome = new CheckService(() => Offset(2026, 12, 20, 9, 0, 0)).Run(
            project,
            new CheckOptions
            {
                OutputDirectory = Path.Combine(scope.Path, "out"),
                StatePath = Path.Combine(scope.Path, "state.json")
            },
            workflow: new InlineProgress<WorkflowSignal>(signals.Add));
        AssertTrue(File.Exists(outcome.WorkbookPath), "workflow test workbook written");
        var stages = new List<string>();
        foreach (WorkflowSignal signal in signals)
            if (stages.Count == 0 || stages[^1] != signal.StepId) stages.Add(signal.StepId);
        AssertSequence(
            WorkflowStepIds.All.Where(id => id != WorkflowStepIds.Done),
            stages);
        AssertTrue(signals.Any(s => s.StepId == WorkflowStepIds.LocateMain && s.Detail!.Contains("MAIN.JBI")),
            "locate-main signal includes MAIN.JBI details");
        AssertTrue(signals.Any(s => s.StepId == WorkflowStepIds.Receive && s.Detail!.Contains("输入：")),
            "receive signal includes input details");

        WorkflowDefinition defaults = WorkflowDefinition.CreateDefault();
        var machine = new WorkflowStateMachine();
        WorkflowSnapshot idle = machine.Snapshot(defaults);
        AssertEqual(WorkflowPhase.Idle, idle.Phase, "initial phase");
        AssertTrue(idle.Steps.All(s => s.State == WorkflowStepState.Pending), "initial states pending");
        machine.Begin("演示工程");
        WorkflowSnapshot receiving = machine.Snapshot(defaults);
        AssertEqual(WorkflowStepState.Active, receiving.Steps.First(s => s.Id == WorkflowStepIds.Receive).State, "receive active");
        AssertTrue(receiving.Steps.All(s => s.State != WorkflowStepState.Done), "new run does not inherit completed states");
        foreach (string id in WorkflowStepIds.All.Where(id => id != WorkflowStepIds.Done))
            machine.Enter(id);
        machine.Complete("完成");
        WorkflowSnapshot completed = machine.Snapshot(defaults);
        AssertEqual(WorkflowPhase.Completed, completed.Phase, "completed phase");
        AssertTrue(completed.Steps.All(s => s.State == WorkflowStepState.Done), "all steps done");
        AssertSequence(WorkflowStepIds.All, completed.History);

        machine.Begin("坏输入");
        machine.Enter(WorkflowStepIds.TraceCalls);
        machine.Fail("boom");
        WorkflowSnapshot failed = machine.Snapshot(repaired);
        AssertEqual(WorkflowPhase.Failed, failed.Phase, "failed phase");
        AssertEqual(WorkflowStepState.Done, failed.Steps.First(s => s.Id == WorkflowStepIds.Receive).State, "previous step done");
        AssertEqual(WorkflowStepState.Failed, failed.Steps.First(s => s.Id == WorkflowStepIds.TraceCalls).State, "current step failed");
        AssertEqual("boom", failed.Detail, "failed detail");
    }

    private static void TestScopeSwitches()
    {
        using var scope = new TempScope("scope");
        string project = CreateSyntheticProject(scope.Path, ("FE020_R01", false), ("FE030_R01", true));
        string output = Path.Combine(scope.Path, "out");
        string statePath = Path.Combine(scope.Path, "state.json");
        var times = new Queue<DateTimeOffset>(
        [
            Offset(2026, 12, 20, 10, 0, 1), Offset(2026, 12, 20, 10, 0, 2),
            Offset(2026, 12, 20, 10, 0, 3), Offset(2026, 12, 20, 10, 0, 4),
            Offset(2026, 12, 20, 10, 0, 5)
        ]);
        var service = new CheckService(() => times.Dequeue());
        var options = new CheckOptions { OutputDirectory = output, StatePath = statePath, LineName = "机舱PLC18" };
        var store = new LedgerStore(statePath);

        CheckOutcome first = service.Run(project, options);
        var state = store.Load();
        ProjectLedger ledger = state.Projects.Single();
        AssertEqual(0, ledger.Scope.DisabledModels.Count, "no model is auto-disabled on first run");
        AssertSequence(["1", "2", "3", "4", "5", "6"],
            ledger.Models.OrderBy(m => m.MainCase, NaturalStringComparer.Instance).Select(m => m.MainCase));
        AssertTrue(ledger.Models.Where(m => m.MainCase is "1" or "2" or "3")
            .All(m => m.Configs.Count == 0), "unused branches do not invent Config 1; only real program numbers are listed");
        AssertTrue(ledger.Models.Any(m => m.MainCase == "4" && m.DisplayName == "主程序 4" && m.ModelCode is null &&
                                           m.Configs.Count >= 2), "neutral program label and observed Config choices stored");

        ModelGroupLedger model4 = ledger.Models.First(m => m.MainCase == "4");
        AssertTrue(first.PreviewRows.Any(r => r.Model == "主程序 4"),
            "before engineer fills a code, workbook uses the neutral program number label");
        model4.ModelCode = "T1E-手填";
        model4.ModelCodeIsManual = true;
        model4.NormalizeLabel();
        store.Save(state);
        CheckOutcome manualCodeRun = service.Run(project, options);
        AssertTrue(manualCodeRun.PreviewRows.Any(r => r.Model == "T1E-手填"), "engineer-entered model code is used in output");
        AssertTrue(manualCodeRun.PreviewRows.All(r => r.Model != "主程序 4"), "auto-derived wrapper name is not used");
        AssertEqual("T1E-手填", store.Load().Projects.Single().Models.First(m => m.MainCase == "4").DisplayName,
            "manual model code persists");

        var codeState = store.Load();
        ProjectLedger codeLedger = codeState.Projects.Single();
        ModelGroupLedger codedModel4 = codeLedger.Models.First(m => m.MainCase == "4");
        codeLedger.Scope.DisabledModels.Add(codedModel4.Key);
        store.Save(codeState);
        CheckOutcome second = service.Run(project, options);
        AssertTrue(second.PreviewRows.All(r => r.Model != "T1E-手填"), "disabled main program number removed from new workbook");
        AssertTrue(second.PreviewRows.Count < manualCodeRun.PreviewRows.Count, "disabled main program reduced output rows");
        AssertTrue(store.Load().Projects.Single().Scope.DisabledModels.Contains(codedModel4.Key), "manual program switch persists");

        var state2 = store.Load();
        ProjectLedger ledger2 = state2.Projects.Single();
        ModelGroupLedger model5 = ledger2.Models.First(m => m.MainCase == "5");
        ConfigLaneLedger config5 = model5.Configs.First(c =>
            second.PreviewRows.Any(r => r.Model == model5.DisplayName && r.Config == c.Lane));
        ledger2.Scope.DisabledConfigs[model5.Key] = [config5.RawKey];
        store.Save(state2);
        CheckOutcome third = service.Run(project, options);
        AssertTrue(third.PreviewRows.All(r =>
            !(r.Model == model5.DisplayName && r.Config == config5.Lane)), "disabled Config switch removed only that row");
        AssertTrue(third.PreviewRows.Count < second.PreviewRows.Count, "disabled Config switch reduced output rows");

        var state3 = store.Load();
        ProjectLedger ledger3 = state3.Projects.Single();
        ledger3.Scope.DisabledModels.Clear();
        ledger3.Scope.DisabledConfigs.Clear();
        store.Save(state3);
        CheckOutcome fourth = service.Run(project, options);
        AssertEqual(first.PreviewRows.Count, fourth.PreviewRows.Count, "re-enabling all switches restores original rows");
        AssertTrue(fourth.PreviewRows.Any(r => r.Model == "T1E-手填"), "re-enabled model returns with manual code");
        AssertTrue(fourth.PreviewRows.Any(r => r.Model == model5.DisplayName && r.Config == config5.Lane),
            "re-enabled Config returns");

        // Simulate a v3 ledger from v1.4.0: auto-derived labels and invented Config 1 for an
        // unused branch are removed on load; engineer-entered codes remain unsupported there.
        var oldState = store.Load();
        oldState.SchemaVersion = 3;
        ModelGroupLedger oldInactive = oldState.Projects.Single().Models.First(m => m.MainCase == "1");
        oldInactive.DisplayName = "1(T15)";
        oldInactive.Configs = [new ConfigLaneLedger { RawKey = "1", Lane = 1 }];
        oldState.Projects.Single().Models.First(m => m.MainCase == "4").ModelCode = null;
        oldState.Projects.Single().Models.First(m => m.MainCase == "4").ModelCodeIsManual = false;
        store.Save(oldState);
        LedgerState migrated = store.Load();
        AssertEqual(LedgerState.CurrentSchemaVersion, migrated.SchemaVersion, "v3 ledger migrated to v4");
        AssertEqual("主程序 1", migrated.Projects.Single().Models.First(m => m.MainCase == "1").DisplayName,
            "auto-derived model name replaced by neutral program number");
        AssertEqual(0, migrated.Projects.Single().Models.First(m => m.MainCase == "1").Configs.Count,
            "invented placeholder Config1 pruned");
    }

    private static void TestZipAndInvalidInput()
    {
        using var scope = new TempScope("zip");
        string project = CreateSyntheticProject(scope.Path, ("FE020_R01", false));
        string zipPath = Path.Combine(scope.Path, "robot-project.zip");
        ZipFile.CreateFromDirectory(project, zipPath, CompressionLevel.Fastest, includeBaseDirectory: true);
        string output = Path.Combine(scope.Path, "out");
        var outcome = new CheckService(() => Offset(2026, 12, 19, 11, 0, 0)).Run(
            zipPath, new CheckOptions { OutputDirectory = output, StatePath = Path.Combine(scope.Path, "zip-state.json") });
        AssertEqual(1, outcome.Statistics.StationCount, "zip station");
        AssertEqual(1, outcome.Statistics.RobotCount, "zip robot");
        AssertTrue(File.Exists(outcome.WorkbookPath), "zip result written");
        AssertEqual("FE020", XlsxReader.Read(outcome.WorkbookPath).Sheets[0].Name, "zip sheet");

        string empty = Path.Combine(scope.Path, "empty");
        Directory.CreateDirectory(empty);
        AssertThrows<WeldInputException>(() => new ProjectAnalyzer().Analyze(empty), "没有找到机器人工程");
        string xlsx = Path.Combine(scope.Path, "result.xlsx");
        File.WriteAllText(xlsx, "placeholder");
        AssertThrows<WeldInputException>(() => InputResolver.Prepare(xlsx), "Excel 核对表");
    }

    private static string CreateSyntheticProject(string tempRoot, params (string Folder, bool RemovePhevWeld)[] robots)
    {
        string source = Path.Combine(_repoRoot, "upstream", "Robot", "UB10R1");
        string project = Path.Combine(tempRoot, "Robot");
        foreach ((string folder, bool removePhev) in robots)
        {
            string target = Path.Combine(project, folder);
            CopyJbiTree(source, target);
            if (removePhev)
            {
                string phev = Path.Combine(target, "T1TP-PHEV-L-R.JBI");
                string text = JbiParser.ReadText(phev);
                const string needle = "CALL JOB:SPOT_T1TP_UB10_R01_PHEV";
                AssertTrue(text.Contains(needle, StringComparison.Ordinal), "fixture contains PHEV call");
                text = text.Replace(needle, "COMM " + needle, StringComparison.Ordinal);
                File.WriteAllText(phev, text, Encoding.GetEncoding(936));
            }
        }
        return project;
    }

    private static void CopyJbiTree(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            if (!string.Equals(Path.GetExtension(file), ".JBI", StringComparison.OrdinalIgnoreCase)) continue;
            string relative = Path.GetRelativePath(source, file);
            string destination = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: false);
        }
    }

    private static string FindRepoRoot()
    {
        string? dir = new DirectoryInfo(AppContext.BaseDirectory).FullName;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "upstream", "Robot", "UB10R1", "MAIN.JBI")))
                return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new DirectoryNotFoundException("cannot locate repository root from " + AppContext.BaseDirectory);
    }

    private static DateTimeOffset Offset(int y, int mo, int d, int h, int mi, int s) =>
        new(y, mo, d, h, mi, s, TimeSpan.FromHours(8));

    private static void AssertEqual<T>(T expected, T actual, string label)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{label}: expected [{expected}], actual [{actual}]");
    }

    private static void AssertTrue(bool condition, string label)
    {
        if (!condition) throw new Exception("assertion failed: " + label);
    }

    private static void AssertSequence<T>(IEnumerable<T> expected, IEnumerable<T> actual)
    {
        T[] e = expected.ToArray(), a = actual.ToArray();
        if (!e.SequenceEqual(a))
            throw new Exception($"sequence mismatch: expected [{string.Join(", ", e)}], actual [{string.Join(", ", a)}]");
    }

    private static void AssertThrows<T>(Action action, string expectedMessagePart) where T : Exception
    {
        try { action(); }
        catch (T ex)
        {
            if (!ex.Message.Contains(expectedMessagePart, StringComparison.Ordinal))
                throw new Exception($"exception message [{ex.Message}] does not contain [{expectedMessagePart}]");
            return;
        }
        throw new Exception("expected exception " + typeof(T).Name + " was not thrown");
    }

    private sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class TempScope : IDisposable
    {
        public string Path { get; }

        public TempScope(string label)
        {
            // Keep test sandboxes under the repository: some managed-device policies deny
            // unmanaged child processes creating directories directly under %TEMP%.
            string root = System.IO.Path.Combine(_repoRoot, ".test-tmp");
            Directory.CreateDirectory(root);
            Path = System.IO.Path.Combine(root, label + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); } catch { }
        }
    }
}
