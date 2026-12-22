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
using WeldPointChecker.Core.Workspace;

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
            ("菱形调用图：共享子程序只展开一次，计数/明细/深度上限保持一致", TestSharedSubroutineNoPathExplosion),
            ("工作流状态机：阶段事件、失败定位、定义保存与手动调整", TestWorkflowStateMachine),
            ("核对范围：默认 1–16 / 位地址、按实际工程自动填充、手动增删/停用与旧状态迁移", TestScopeSwitches),
            ("变量名可配置：主程序号/Config 自定义变量、默认 I001/I003、持久化与重新核对", TestScopeVariables),
            ("静态分析规则：关键字、追加计数指令、注释前缀、工程持久化与审计", TestStaticAnalysisRules),
            ("旧核对表修复：Allow Edit Range 旧文件在打开前改为锁定数据区", TestLegacyWorkbookRepair),
            ("更名迁移：旧默认输出目录切到新名称，自定义目录与历史路径不变", TestRenameMigration),
            ("工厂工作区：一个目录保存台账/流程/结果，目录移动后路径自动重定位，旧台账可迁入", TestFactoryWorkspace)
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
        PrepareAllConfigs(project, statePath, output, "机舱PLC18");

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
        AssertEqual(WorkbookDocument.FooterTextFor("A4:D35"), fe020.Get("A37"), "footer states only the data range is locked");
        AssertOnlyDataRangeLocked(fe020, "A4:D35", "E5");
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
        AssertEqual(WorkbookDocument.FooterTextFor("A4:D17"), fe030.Get("A19"), "single-robot footer row after compact layout");
        AssertOnlyDataRangeLocked(fe030, "A4:D17", "E5");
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
        AssertEqual(WorkbookDocument.FooterTextFor("A4:E35"), secondFe020.Get("A37"), "footer expands with the data range");
        AssertOnlyDataRangeLocked(secondFe020, "A4:E35", "F5");
        AssertOnlyDataRangeLocked(secondBook.FindSheet("FE030")!, "A4:E17", "F5");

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
        AssertEqual(WorkbookDocument.FooterTextFor("A4:F17"), thirdFe030.Get("A19"), "three-run footer tracks the data range");
        AssertOnlyDataRangeLocked(thirdFe020, "A4:F35", "G5");
        AssertOnlyDataRangeLocked(thirdFe030, "A4:F17", "G5");
        AssertTrue(thirdFe020.MergedRanges.Contains("D1:F1"), "three-run date header merge");
        AssertTrue(third.PreviewRows.Single(r => r.Station == "FE020" && r.Robot == "FE020_R01" && r.Config == 52).Count == 9,
            "preview reflects current run, not history");

        // A Config that disappears from a later JBI version must remain as a historical-only
        // row: the old columns keep their counts and only the newest column is empty.
        string historyProject = CreateSyntheticProject(
            Path.Combine(scope.Path, "history"), ("FE020_R01", false));
        string historyOut = Path.Combine(scope.Path, "history-out");
        string historyState = Path.Combine(scope.Path, "history-state.json");
        var historyTimes = new Queue<DateTimeOffset>(
        [
            Offset(2026, 12, 20, 8, 0, 1), Offset(2026, 12, 20, 8, 0, 2)
        ]);
        var historyService = new CheckService(() => historyTimes.Dequeue());
        var historyOptions = new CheckOptions
        {
            OutputDirectory = historyOut, StatePath = historyState, LineName = "历史保留"
        };
        CheckOutcome historyFirst = historyService.Run(historyProject, historyOptions);
        XlsxSheet historyFirstSheet = XlsxReader.Read(historyFirst.WorkbookPath).FindSheet("FE020")!;
        AssertTrue(historyFirstSheet.Cells.Values.Contains("62"), "first run has Config 62");

        string phevProgram = Path.Combine(historyProject, "FE020_R01", "T1TP-PHEV-L-R.JBI");
        string phevText = JbiParser.ReadText(phevProgram);
        const string phevCall = "CALL JOB:SPOT_T1TP_UB10_R01_PHEV";
        AssertTrue(phevText.Contains(phevCall, StringComparison.Ordinal), "fixture contains the PHEV call");
        File.WriteAllText(phevProgram, phevText.Replace(phevCall, "COMM " + phevCall, StringComparison.Ordinal),
            Encoding.GetEncoding(936));

        CheckOutcome historySecond = historyService.Run(historyProject, historyOptions);
        AssertTrue(historySecond.PreviewRows.All(r => r.Config is not (62 or 63)),
            "removed Configs are no longer current rows");
        XlsxSnapshot historyBook = XlsxReader.Read(historySecond.WorkbookPath);
        XlsxSheet historySheet = historyBook.FindSheet("FE020")!;
        int row62 = historySheet.Cells
            .Where(kv => kv.Value == "62" && ParseCellReference(kv.Key).Column == 3)
            .Select(kv => ParseCellReference(kv.Key).Row)
            .Single();
        AssertTrue(historySheet.Get($"D{row62}") is not null, "old count is kept for removed Config 62");
        AssertTrue(historySheet.Get($"E{row62}") is null, "newest column stays empty for removed Config 62");
        AssertEqual(2, historySecond.Statistics.HistoricalOnlyRowCount, "two removed Configs remain historical rows");
        AssertTrue(historySheet.Cells.Values.Contains("63"), "Config 63 historical row is also kept");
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
        PrepareAllConfigs(root, state, output);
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
        AssertEqual(WorkbookDocument.FooterTextFor("A4:D8"), sheet.Get("A10"), "footer");
        AssertOnlyDataRangeLocked(sheet, "A4:D8", "E4");
        AssertTrue(sheet.MergedRanges.Contains("A4:A6") && sheet.MergedRanges.Contains("A7:A8"), "robot merges");
        AssertTrue(sheet.MergedRanges.Contains("B4:B6") && sheet.MergedRanges.Contains("B7:B8"), "model merges");
    }

    private static void TestSharedSubroutineNoPathExplosion()
    {
        using var scope = new TempScope("diamond-graph");
        string robot = Path.Combine(scope.Path, "Robot", "UB20_R01");
        Directory.CreateDirectory(robot);

        // MAIN.JBI → S1..S4 (four independent paths) → M1 → (two HUB calls per level) …
        // Every M level doubles the path count, so the old per-path DFS expanded 2^20 paths
        // into the same HUB socket.
        var builder = new StringBuilder();
        builder.AppendLine("/JOB");
        builder.AppendLine("SWITCH I001");
        builder.AppendLine("CASE 4");
        builder.AppendLine("  SWITCH I003");
        for (int config = 1; config <= 8; config *= 2)
        {
            builder.AppendLine($"  CASE {config}");
            builder.AppendLine("    CALL JOB:P04_T1E");
        }
        builder.AppendLine("  ENDSWITCH");
        builder.AppendLine("ENDSWITCH");
        File.WriteAllText(Path.Combine(robot, "MAIN.JBI"), builder.ToString(), Encoding.ASCII);
        File.WriteAllText(Path.Combine(robot, "P04_T1E.JBI"),
            string.Join("\r\n", Enumerable.Range(1, 4).Select(i => $"CALL JOB:S{i}")) + "\r\n", Encoding.ASCII);

        const int masterDepth = 20;
        for (int i = 1; i <= masterDepth; i++)
        {
            string calls = i == masterDepth
                ? "CALL JOB:HUB\r\nCALL JOB:HUB\r\n"
                : $"CALL JOB:M{i + 1}\r\nCALL JOB:M{i + 1}\r\n";
            File.WriteAllText(Path.Combine(robot, $"M{i}.JBI"), calls, Encoding.ASCII);
        }
        for (int i = 1; i <= 4; i++)
            File.WriteAllText(Path.Combine(robot, $"S{i}.JBI"), "CALL JOB:M1\r\n", Encoding.ASCII);
        File.WriteAllText(Path.Combine(robot, "HUB.JBI"),
            "CALL JOB:LEAF1\r\nCALL JOB:LEAF2\r\n", Encoding.ASCII);
        File.WriteAllText(Path.Combine(robot, "LEAF1.JBI"), "SVSPOTMOV\r\nSVSPOTMOV\r\n", Encoding.ASCII);
        File.WriteAllText(Path.Combine(robot, "LEAF2.JBI"), "SVSPOTMOV\r\n", Encoding.ASCII);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        ProjectAnalysis analysis = new ProjectAnalyzer().Analyze(robot);
        stopwatch.Stop();

        AssertTrue(stopwatch.Elapsed < TimeSpan.FromSeconds(20),
            $"analysis must not explode exponentially (took {stopwatch.Elapsed.TotalSeconds:F1}s)");
        AssertEqual(0, analysis.Diagnostics.Count, "no diagnostics on a well-formed graph");
        AssertEqual(1, analysis.Robots.Count, "one robot");
        AssertEqual(4, analysis.Robots[0].Rows.Count, "four Config rows");
        // Each of the 8 configs reaches HUB through 4 × 2^20 distinct CALL spellings; each HUB
        // call reaches LEAF1 (2 points) and LEAF2 (1 point) once per spelling.
        long spellingsPerConfig = 4L * (1L << masterDepth);
        foreach (RawCheckRow row in analysis.Robots[0].Rows)
        {
            AssertEqual(3L * spellingsPerConfig, row.SpotCount, $"Config {row.RawConfigKey} spot count");
            WeldProgramHit leaf1 = row.WeldPrograms.Single(h => h.ProgramName == "LEAF1.JBI");
            WeldProgramHit leaf2 = row.WeldPrograms.Single(h => h.ProgramName == "LEAF2.JBI");
            AssertEqual(2, leaf1.SpotCount, "LEAF1 points per visit");
            AssertEqual(spellingsPerConfig, (long)leaf1.Occurrences, "LEAF1 visit count");
            AssertEqual(1, leaf2.SpotCount, "LEAF2 points per visit");
            AssertEqual(spellingsPerConfig, (long)leaf2.Occurrences, "LEAF2 visit count");
        }

        // Cycle detection must remain intact: a subgraph that points back into an outer
        // ancestor must not be cached into a reusable summary.
        using var cycleScope = new TempScope("diamond-cycle");
        string cycleRobot = Path.Combine(cycleScope.Path, "Robot", "UB30_R01");
        Directory.CreateDirectory(cycleRobot);
        File.WriteAllText(Path.Combine(cycleRobot, "MAIN.JBI"),
            "SWITCH I001\r\nCASE 4\r\n CALL JOB:P04_T1E\r\nENDSWITCH\r\n", Encoding.ASCII);
        File.WriteAllText(Path.Combine(cycleRobot, "P04_T1E.JBI"),
            "SWITCH I003\r\nCASE 1\r\n CALL JOB:A\r\nCASE 2\r\n CALL JOB:A\r\nENDSWITCH\r\n", Encoding.ASCII);
        File.WriteAllText(Path.Combine(cycleRobot, "A.JBI"), "CALL JOB:B\r\n", Encoding.ASCII);
        File.WriteAllText(Path.Combine(cycleRobot, "B.JBI"), "CALL JOB:A\r\nSVSPOTMOV\r\n", Encoding.ASCII);
        ProjectAnalysis cycleAnalysis = new ProjectAnalyzer().Analyze(cycleRobot);
        AssertEqual(2, cycleAnalysis.Robots[0].Rows.Count, "both Configs still produce rows");
        AssertTrue(cycleAnalysis.Robots[0].Rows.All(r => r.SpotCount == 1),
            "cyclic subgraph still counts A→B once per configuration");
        AssertTrue(cycleAnalysis.Diagnostics.All(d => d.Code == "CallCycle"),
            "cycle diagnostics preserved");

        // MaxCallDepth must still cap an intentionally over-deep chain after memoization.
        using var deepScope = new TempScope("deep-chain");
        string deepRobot = Path.Combine(deepScope.Path, "Robot", "UB40_R01");
        Directory.CreateDirectory(deepRobot);
        File.WriteAllText(Path.Combine(deepRobot, "MAIN.JBI"),
            "SWITCH I001\r\nCASE 4\r\n CALL JOB:P04_T1E\r\nENDSWITCH\r\n", Encoding.ASCII);
        File.WriteAllText(Path.Combine(deepRobot, "P04_T1E.JBI"),
            "SWITCH I003\r\nCASE 1\r\n CALL JOB:D1\r\nENDSWITCH\r\n", Encoding.ASCII);
        const int chainLength = 120;
        for (int i = 1; i <= chainLength; i++)
        {
            string body = i == chainLength
                ? "SVSPOTMOV\r\n"
                : $"CALL JOB:D{i + 1}\r\n";
            File.WriteAllText(Path.Combine(deepRobot, $"D{i}.JBI"), body, Encoding.ASCII);
        }
        ProjectAnalysis deepAnalysis = new ProjectAnalyzer().Analyze(deepRobot);
        AssertEqual(0, deepAnalysis.Robots.Count(r => r.Rows.Count > 0),
            "robot with only an over-deep chain has no welding rows");
        AssertTrue(deepAnalysis.Diagnostics.Any(d => d.Code == "CallDepthLimit"),
            "CallDepthLimit diagnostic preserved");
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

        WorkflowDefinition oldDescription = WorkflowDefinition.CreateDefault();
        oldDescription.Steps.First(s => s.Id == WorkflowStepIds.SwitchCases).Description =
            "读取 I001 主车型与 I003 Config 分支";
        new WorkflowStore(workflowPath).Save(oldDescription);
        WorkflowDefinition upgradedDescription = new WorkflowStore(workflowPath).Load();
        AssertEqual(WorkflowDefaults.DescriptionOf(WorkflowStepIds.SwitchCases),
            upgradedDescription.Steps.First(s => s.Id == WorkflowStepIds.SwitchCases).Description,
            "untouched old I001/I003 step description is upgraded to the generic variable wording");

        WorkflowDefinition oldCountWording = WorkflowDefinition.CreateDefault();
        WorkflowStepDefinition oldSpot = oldCountWording.Steps.First(s => s.Id == WorkflowStepIds.SpotCount);
        oldSpot.Label = "统计 SVSPOTMOV";
        oldSpot.Description = "按焊接程序累计 SVSPOTMOV 数量";
        oldCountWording.Steps.First(s => s.Id == WorkflowStepIds.WeldProgram).Description =
            "识别含 SVSPOTMOV 的焊接程序";
        new WorkflowStore(workflowPath).Save(oldCountWording);
        WorkflowDefinition upgradedCount = new WorkflowStore(workflowPath).Load();
        AssertEqual(WorkflowDefaults.LabelOf(WorkflowStepIds.SpotCount),
            upgradedCount.Steps.First(s => s.Id == WorkflowStepIds.SpotCount).Label,
            "old SVSPOTMOV default step label is upgraded to the configurable count instruction wording");
        AssertEqual(WorkflowDefaults.DescriptionOf(WorkflowStepIds.SpotCount),
            upgradedCount.Steps.First(s => s.Id == WorkflowStepIds.SpotCount).Description,
            "old SVSPOTMOV step descriptions are upgraded");
        AssertEqual(WorkflowDefaults.DescriptionOf(WorkflowStepIds.WeldProgram),
            upgradedCount.Steps.First(s => s.Id == WorkflowStepIds.WeldProgram).Description,
            "old weld-program description mentions the configured count instructions");

        // The real checker must emit the running states in the same order the UI animates.
        string project = CreateSyntheticProject(scope.Path, ("FE020_R01", false));
        string workflowOutput = Path.Combine(scope.Path, "out");
        string workflowState = Path.Combine(scope.Path, "state.json");
        PrepareAllConfigs(project, workflowState, workflowOutput);
        var signals = new List<WorkflowSignal>();
        CheckOutcome outcome = new CheckService(() => Offset(2026, 12, 20, 9, 0, 0)).Run(
            project,
            new CheckOptions
            {
                OutputDirectory = workflowOutput,
                StatePath = workflowState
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

        // Generic scope: 16 main programs (1..16), each with the eight bit-address Configs.
        var presetLedger = new ProjectLedger { LineName = "预设" };
        ScopePresets.ApplyBuiltInDefaults(presetLedger);
        AssertSequence(Enumerable.Range(1, 16).Select(i => i.ToString()).ToArray(),
            presetLedger.Models.Select(m => m.MainCase).ToArray());
        AssertTrue(presetLedger.Models.All(m => m.Configs.Count == 8), "each preset main program has 8 bit Configs");
        AssertSequence(["1", "2", "4", "8", "16", "32", "64", "128"],
            presetLedger.Models[0].Configs.Select(c => c.RawKey).ToArray());
        AssertTrue(ScopePresets.IsByteValue(0) && ScopePresets.IsByteValue(255) && !ScopePresets.IsByteValue(256),
            "main-program numbers and Config values use the byte range 0..255");

        // No manual setup: the first run fills the scope back from the real project.
        ProjectAnalysis analysis = new ProjectAnalyzer().Analyze(project);
        CheckOutcome first = service.Run(project, options);
        AssertEqual(analysis.AllRows.Count(), first.PreviewRows.Count,
            "first automatic run includes every observed Config row");
        AssertTrue(first.PreviewRows.All(r => r.Model is "主程序 4" or "主程序 5" or "主程序 6"),
            "automatic main programs are the actual CASE values 4/5/6, not the generic 1..16 preset");
        AssertTrue(first.PreviewRows.Any(r => r.Config == 40) && first.PreviewRows.Any(r => r.Config == 63),
            "automatic Config lists include real values beyond the bit-address preset");

        LedgerState afterFirst = store.Load();
        ProjectLedger ledger1 = afterFirst.Projects.Single();
        AssertEqual(false, ledger1.Scope.MainProgramsManual, "automatic main-program list is not marked manual");
        AssertEqual(false, ledger1.Scope.ConfigsManual, "automatic Config list is not marked manual");
        AssertEqual(0, ledger1.Scope.DisabledModels.Count, "no main program is auto-disabled");
        AssertEqual(1, ledger1.Runs.Count, "first automatic run is recorded");
        AssertTrue(File.ReadAllText(first.AuditPath).Contains("\"范围来源\"", StringComparison.Ordinal) &&
                   File.ReadAllText(first.AuditPath).Contains("\"按工程自动\"", StringComparison.Ordinal),
            "audit records that both lists were filled automatically from the project");
        AssertSequence(analysis.ModelCatalog.OrderBy(c => c.MainCase, NaturalStringComparer.Instance)
                .Select(c => c.MainCase).ToArray(),
            ledger1.Models.OrderBy(m => m.MainCase, NaturalStringComparer.Instance)
                .Select(m => m.MainCase).ToArray());
        foreach (IGrouping<string, RawCheckRow> group in analysis.AllRows.GroupBy(r => r.ModelKey, StringComparer.Ordinal))
        {
            string[] expectedConfigs = group.Select(r => r.RawConfigKey).Distinct()
                .OrderBy(value => int.Parse(value, CultureInfo.InvariantCulture)).ToArray();
            AssertSequence(expectedConfigs, ledger1.Models.Single(m => m.Key == group.Key)
                .Configs.Select(c => c.RawKey).ToArray());
        }
        foreach (ModelGroupLedger inactive in ledger1.Models.Where(model =>
                     !analysis.AllRows.Any(row => string.Equals(row.ModelKey, model.Key, StringComparison.Ordinal))))
        {
            AssertEqual(0, inactive.Configs.Count,
                "a structural main candidate with no active Config rows must not invent default Configs in auto mode");
        }
        AssertTrue(ledger1.Models.Any(model => model.Configs.Count == 0),
            "synthetic fixture includes disabled/remark-only main candidates and shows them without fake Configs");
        int model5ConfigCount = ledger1.Models.First(m => m.MainCase == "5").Configs.Count;
        AssertTrue(model5ConfigCount > 0, "automatic Config list for program 5 is populated");
        int model5Rows = first.PreviewRows.Count(r => r.Model == "主程序 5");
        int model4OneRows = first.PreviewRows.Count(r => r.Model == "主程序 4" && r.Config == 1);
        int model4TwoRows = first.PreviewRows.Count(r => r.Model == "主程序 4" && r.Config == 2);
        int model4FortyRows = first.PreviewRows.Count(r => r.Model == "主程序 4" && r.Config == 40);
        int model4SelectedRows = model4OneRows + model4TwoRows + model4FortyRows;
        AssertTrue(model4OneRows > 0 && model4FortyRows > 0, "baseline includes observed Configs 1 and 40");

        // Once Configs are manually maintained, the next run must not overwrite them. Main
        // programs are still automatic because only the Config list was edited.
        ProjectLedger pending = ledger1;
        pending.Scope.ConfigsManual = true;
        ModelGroupLedger model4 = pending.Models.First(m => m.MainCase == "4");
        model4.Configs =
        [
            new ConfigLaneLedger { RawKey = "1", Lane = 1 },
            new ConfigLaneLedger { RawKey = "2", Lane = 2 },
            new ConfigLaneLedger { RawKey = "40", Lane = 40 }
        ];
        model4.ModelCode = "T1E-手填";
        model4.ModelCodeIsManual = true;
        model4.NormalizeLabel();
        pending.Models.First(m => m.MainCase == "6").Configs.Clear();
        store.Save(afterFirst);

        CheckOutcome second = service.Run(project, options);
        AssertEqual(model4SelectedRows + model5Rows, second.PreviewRows.Count,
            "manual Config lists survive a re-run; untouched program 5 keeps its automatic Configs");
        AssertTrue(second.PreviewRows.All(r => r.Model != "主程序 6" && r.Model != "T1E-手填" || r.Config is 1 or 2 or 40),
            "a cleared Config list stays empty and removed Configs stay removed");
        AssertTrue(second.PreviewRows.Any(r => r.Model == "T1E-手填" && r.Config == 40),
            "engineer-entered model code is used in output");
        AssertTrue(second.PreviewRows.All(r => r.Model != "主程序 4"),
            "wrapper-derived name is not used after engineer fills the code");
        AssertSequence(["1", "2", "40"], store.Load().Projects.Single()
            .Models.First(m => m.MainCase == "4").Configs.Select(c => c.RawKey));
        AssertEqual("T1E-手填", store.Load().Projects.Single()
            .Models.First(m => m.MainCase == "4").DisplayName, "manual model code persists");

        LedgerState state2 = store.Load();
        ProjectLedger ledger2 = state2.Projects.Single();
        ModelGroupLedger codedModel4 = ledger2.Models.First(m => m.MainCase == "4");
        ledger2.Scope.DisabledModels.Add(codedModel4.Key);
        store.Save(state2);
        CheckOutcome third = service.Run(project, options);
        AssertEqual(model5Rows, third.PreviewRows.Count,
            "disabling main program 4 removes all of its rows");
        AssertTrue(third.PreviewRows.All(r => r.Model != "T1E-手填"), "disabled main program number removed");
        AssertTrue(store.Load().Projects.Single().Scope.DisabledModels.Contains(codedModel4.Key),
            "manual main-program switch persists");

        LedgerState state3 = store.Load();
        ProjectLedger ledger3 = state3.Projects.Single();
        ModelGroupLedger model4Enabled = ledger3.Models.First(m => m.MainCase == "4");
        ledger3.Scope.DisabledModels.Remove(model4Enabled.Key);
        ledger3.Scope.DisabledConfigs[model4Enabled.Key] = ["2"];
        store.Save(state3);
        CheckOutcome fourth = service.Run(project, options);
        AssertEqual(model4OneRows + model4FortyRows + model5Rows, fourth.PreviewRows.Count,
            "re-enabled program 4 minus its disabled Config 2");
        AssertTrue(fourth.PreviewRows.All(r => !(r.Model == "T1E-手填" && r.Config == 2)),
            "disabled Config 2 removes only that Config's rows");
        AssertTrue(fourth.PreviewRows.Any(r => r.Model == "T1E-手填" && r.Config == 1),
            "other Configs of the same program remain");

        // Re-read after the fourth run: deleting Configs is a manual edit and must stick.
        LedgerState state4 = store.Load();
        ProjectLedger ledger4 = state4.Projects.Single();
        ModelGroupLedger editableModel4 = ledger4.Models.First(m => m.MainCase == "4");
        editableModel4.Configs.RemoveAll(c => c.RawKey is "2" or "40");
        ledger4.Scope.DisabledConfigs.Remove(editableModel4.Key);
        ledger4.Scope.ConfigsManual = true;
        store.Save(state4);
        CheckOutcome fifth = service.Run(project, options);
        AssertEqual(model4OneRows + model5Rows, fifth.PreviewRows.Count,
            "only the manually kept Config 1 remains for program 4; program 5 keeps automatic Configs");
        AssertTrue(fifth.PreviewRows.All(r => r.Model != "主程序 6"),
            "re-run never refills a Config list the engineer explicitly cleared");
        AssertSequence(["1"], store.Load().Projects.Single()
            .Models.First(m => m.MainCase == "4").Configs.Select(c => c.RawKey));

        // Old ledgers: v4->v5 clears old auto Configs, then v7 installs the generic preset.
        // Manual model codes, valid main-program switches and all history survive.
        LedgerState legacy = store.Load();
        int savedRunCount = legacy.Projects.Single().Runs.Count;
        legacy.SchemaVersion = 4;
        ProjectLedger legacyProject = legacy.Projects.Single();
        legacyProject.Models.First(m => m.MainCase == "6").Configs =
        [
            new ConfigLaneLedger { RawKey = "60", Lane = 60 },
            new ConfigLaneLedger { RawKey = "61", Lane = 61 }
        ];
        legacyProject.Models.First(m => m.MainCase == "4").ModelCode = "T1E-手填";
        legacyProject.Models.First(m => m.MainCase == "4").ModelCodeIsManual = true;
        legacyProject.Scope.DisabledModels = [legacyProject.Models.First(m => m.MainCase == "5").Key];
        legacyProject.Scope.DisabledConfigs[legacyProject.Models.First(m => m.MainCase == "6").Key] = ["61"];
        store.Save(legacy);
        LedgerState migrated = store.Load();
        AssertEqual(LedgerState.CurrentSchemaVersion, migrated.SchemaVersion, "v4 ledger migrates to current schema");
        ProjectLedger migratedProject = migrated.Projects.Single();
        AssertEqual(16, migratedProject.Models.Count, "old automatic state receives the 1..16 preset");
        AssertTrue(migratedProject.Models.All(m => m.Configs.Count == 8),
            "each preset main program receives the 8 bit-address Configs");
        AssertEqual(false, migratedProject.Scope.ConfigsManual, "migrated preset stays in automatic mode");
        AssertSequence(["5"], migratedProject.Scope.DisabledModels.ToArray());
        AssertTrue(migratedProject.Scope.DisabledModels.Contains("5"), "valid main-program switch survives the migration");
        AssertEqual("T1E-手填", migratedProject.Models.First(m => m.MainCase == "4").DisplayName,
            "manual model code is preserved");
        AssertEqual(savedRunCount, migratedProject.Runs.Count, "all history runs are preserved");
        AssertEqual(Path.GetFullPath(project), migratedProject.SourcePath, "source path survives migration");

        // v3 chains through v4/v5/v6 into v7: neutral label plus the generic preset.
        migrated.SchemaVersion = 3;
        ModelGroupLedger oldInactive = migratedProject.Models.First(m => m.MainCase == "1");
        oldInactive.DisplayName = "1(T15)";
        oldInactive.Configs = [new ConfigLaneLedger { RawKey = "1", Lane = 1 }];
        store.Save(migrated);
        LedgerState migratedFromV3 = store.Load();
        AssertEqual(LedgerState.CurrentSchemaVersion, migratedFromV3.SchemaVersion, "v3 ledger chains to current schema");
        AssertEqual("主程序 1", migratedFromV3.Projects.Single().Models.First(m => m.MainCase == "1").DisplayName,
            "auto-derived model name replaced by neutral program number");
        AssertEqual(8, migratedFromV3.Projects.Single().Models.First(m => m.MainCase == "1").Configs.Count,
            "v3 migration ends with the eight default bit-address Configs");

        // A manual Config list must not be repopulated when the automatic main-program refresh
        // discovers models that were removed from the stored list.
        string manualOut = Path.Combine(scope.Path, "out-manual");
        string manualStatePath = Path.Combine(scope.Path, "manual-state.json");
        var manualTimes = new Queue<DateTimeOffset>(
        [
            Offset(2026, 12, 20, 12, 0, 1), Offset(2026, 12, 20, 12, 0, 2)
        ]);
        var manualService = new CheckService(() => manualTimes.Dequeue());
        var manualOptions = new CheckOptions
        {
            OutputDirectory = manualOut, StatePath = manualStatePath, LineName = "机舱PLC18"
        };
        manualService.Run(project, manualOptions);
        var manualStore = new LedgerStore(manualStatePath);
        LedgerState manualState = manualStore.Load();
        ProjectLedger manualProject = manualState.Projects.Single();
        manualProject.Scope.MainProgramsManual = false;
        manualProject.Scope.ConfigsManual = true;
        manualProject.Models.RemoveAll(m => m.MainCase != "4");
        manualProject.Models.Single().Configs =
        [
            new ConfigLaneLedger { RawKey = "1", Lane = 1 },
            new ConfigLaneLedger { RawKey = "40", Lane = 40 }
        ];
        manualStore.Save(manualState);
        CheckOutcome manualOutcome = manualService.Run(project, manualOptions);
        AssertTrue(manualOutcome.PreviewRows.All(r => r.Model == "主程序 4" && r.Config is 1 or 40),
            "automatic main-program refresh does not add Configs behind a manual Config list");
        AssertTrue(manualStore.Load().Projects.Single().Models
                .Where(m => m.MainCase != "4").All(m => m.Configs.Count == 0),
            "newly rediscovered main programs keep an empty manual Config list");
    }
    private static void TestScopeVariables()
    {
        using var scope = new TempScope("scope-variables");
        string projectRoot = Path.Combine(scope.Path, "Robot", "CX10_R01");
        Directory.CreateDirectory(projectRoot);
        File.WriteAllText(Path.Combine(projectRoot, "MAIN.JBI"),
            "NOP\r\nSWITCH D100 CASE 7\r\n CALL JOB:P07_CUSTOM\r\nENDSWITCH\r\n", Encoding.ASCII);
        File.WriteAllText(Path.Combine(projectRoot, "P07_CUSTOM.JBI"),
            "NOP\r\nCALL JOB:MID_CONFIG\r\n", Encoding.ASCII);
        File.WriteAllText(Path.Combine(projectRoot, "MID_CONFIG.JBI"),
            "NOP\r\nSWITCH I003 CASE 99\r\n CALL JOB:CONFIG\r\nENDSWITCH\r\n", Encoding.ASCII);
        File.WriteAllText(Path.Combine(projectRoot, "CONFIG.JBI"),
            "NOP\r\nSWITCH D200 CASE 9\r\n CALL JOB:WELD_A\r\nCASE 12\r\n CALL JOB:WELD_B\r\nENDSWITCH\r\n",
            Encoding.ASCII);
        File.WriteAllText(Path.Combine(projectRoot, "WELD_A.JBI"),
            "SVSPOTMOV\r\nSVSPOTMOV\r\nSVSPOTMOV\r\n", Encoding.ASCII);
        File.WriteAllText(Path.Combine(projectRoot, "WELD_B.JBI"),
            "SVSPOTMOV\r\nSVSPOTMOV\r\nSVSPOTMOV\r\nSVSPOTMOV\r\nSVSPOTMOV\r\n", Encoding.ASCII);

        // Defaults stay I001/I003: the legacy I003=99 still wins, so both D200 branches fold into 99.
        AssertEqual("I001", ScopeVariableNames.Default.MainProgramVariable, "default main variable");
        AssertEqual("I003", ScopeVariableNames.Default.ConfigVariable, "default Config variable");
        ScopeVariableNames normalized = new ScopeVariableNames(" d100 ", "d200").Normalize();
        AssertEqual("D100", normalized.MainProgramVariable, "main variable normalized to uppercase");
        AssertEqual("D200", normalized.ConfigVariable, "Config variable normalized to uppercase");
        ScopeVariableNames fallback = new ScopeVariableNames("D100", "d100").Normalize();
        AssertEqual("I003", fallback.ConfigVariable, "equal variable names fall back to the default Config variable");
        AssertTrue(!ScopeVariableNames.IsValidVariableName("D 100"), "whitespace is not a valid variable name");
        AssertTrue(!ScopeVariableNames.IsValidVariableName(""), "empty is not a valid variable name");

        var analyzer = new ProjectAnalyzer();
        ProjectAnalysis defaultAnalysis = analyzer.Analyze(projectRoot);
        AssertEqual(1, defaultAnalysis.AllRows.Count(), "default variables fold both D200 branches into I003=99");
        AssertEqual("99", defaultAnalysis.AllRows.Single().RawConfigKey, "default Config key");
        AssertEqual(8, defaultAnalysis.AllRows.Single().SpotCount, "default variables aggregate both branches");
        AssertEqual(0, ProjectAnalyzer.DiscoverModelCatalog(projectRoot).Count,
            "default candidate scan does not pretend D100 is I001");
        AssertEqual("7", ProjectAnalyzer.DiscoverModelCatalog(projectRoot, "D100").Single().MainCase,
            "candidate scan follows the configured main-program variable");

        var custom = new ScopeVariableNames("D100", "D200");
        ProjectAnalysis customAnalysis = analyzer.Analyze(
            projectRoot, variableSelector: _ => custom);
        AssertSequence(["9", "12"], customAnalysis.AllRows.Select(r => r.RawConfigKey).ToArray());
        AssertEqual(3, customAnalysis.AllRows.Single(r => r.RawConfigKey == "9").SpotCount, "D200=9 count");
        AssertEqual(5, customAnalysis.AllRows.Single(r => r.RawConfigKey == "12").SpotCount, "D200=12 count");
        AssertTrue(customAnalysis.AllRows.All(r => r.MainCase == "7"), "D100=7 is the main program number");
        AssertEqual("7", customAnalysis.ModelCatalog.Single().MainCase, "catalog uses D100 for the model");
        string branch9 = customAnalysis.AllRows.Single(r => r.RawConfigKey == "9").OriginalBranch;
        AssertTrue(branch9.Contains("I003=99", StringComparison.Ordinal) &&
                   branch9.Contains("D200=9", StringComparison.Ordinal),
            "original decision chain is retained");

        // First import with defaults auto-fills the observed Config 99. The engineer then
        // changes the variable names and explicitly replaces the Config list with 9/12.
        string output = Path.Combine(scope.Path, "out");
        string statePath = Path.Combine(scope.Path, "state.json");
        var options = new CheckOptions { OutputDirectory = output, StatePath = statePath, LineName = "CX10" };
        CheckOutcome defaultRun = new CheckService(() => Offset(2026, 12, 21, 10, 0, 0))
            .Run(projectRoot, options);
        AssertEqual(99, defaultRun.PreviewRows.Single().Config, "default variables auto-fill observed Config 99");
        var store = new LedgerStore(statePath);
        LedgerState state = store.Load();
        ProjectLedger project = state.Projects.Single();
        AssertEqual("I001", project.Scope.MainProgramVariable, "new project starts with I001");
        AssertEqual("I003", project.Scope.ConfigVariable, "new project starts with I003");
        project.Scope.MainProgramVariable = "D100";
        project.Scope.ConfigVariable = "D200";
        project.Scope.ConfigsManual = true;
        ModelGroupLedger model7 = project.Models.Single(m => m.MainCase == "7");
        model7.Configs =
        [
            new ConfigLaneLedger { RawKey = "9", Lane = 9 },
            new ConfigLaneLedger { RawKey = "12", Lane = 12 }
        ];
        store.Save(state);

        var signals = new List<WorkflowSignal>();
        var service = new CheckService(() => Offset(2026, 12, 21, 10, 1, 0));
        CheckOutcome first = service.Run(projectRoot, options, workflow: new InlineProgress<WorkflowSignal>(signals.Add));
        AssertEqual(2, first.PreviewRows.Count, "custom variable run emits D200=9 and D200=12");
        AssertEqual(3, first.PreviewRows.Single(r => r.Config == 9).Count, "preview D200=9 count");
        AssertEqual(5, first.PreviewRows.Single(r => r.Config == 12).Count, "preview D200=12 count");
        string switchDetail = signals.First(s => s.StepId == WorkflowStepIds.SwitchCases).Detail ?? "";
        AssertTrue(switchDetail.Contains("D100", StringComparison.Ordinal) &&
                   switchDetail.Contains("D200", StringComparison.Ordinal),
            "workflow step 06 reports the actual configured variable names");
        string audit = File.ReadAllText(first.AuditPath);
        AssertTrue(audit.Contains("\"主程序号\": \"D100\"", StringComparison.Ordinal) &&
                   audit.Contains("\"Config\": \"D200\"", StringComparison.Ordinal),
            "audit records the configured variable names");
        AssertTrue(audit.Contains("D200=9", StringComparison.Ordinal), "audit branch labels use D200");

        LedgerState saved = store.Load();
        ProjectScopeSettings savedScope = saved.Projects.Single().Scope;
        AssertEqual("D100", savedScope.MainProgramVariable, "main variable persists");
        AssertEqual("D200", savedScope.ConfigVariable, "Config variable persists");

        // Reopening and re-running must apply the persisted variable names before analysis.
        savedScope.DisabledConfigs[model7.Key] = ["12"];
        store.Save(saved);
        CheckOutcome second = service.Run(projectRoot, options);
        AssertEqual(1, second.PreviewRows.Count, "persisted D100/D200 names drive the next run");
        AssertEqual(9, second.PreviewRows[0].Config, "only D200=9 remains enabled");
        AssertEqual(3, second.PreviewRows[0].Count, "D200=9 count after reload");
    }

    private static void TestStaticAnalysisRules()
    {
        using var scope = new TempScope("static-rules");

        // Defaults preserve the existing Yaskawa vocabulary.
        StaticAnalysisRules defaults = StaticAnalysisRules.Default;
        AssertEqual("CALL", defaults.CallKeyword, "default call keyword");
        AssertEqual("SWITCH", defaults.SwitchKeyword, "default switch keyword");
        AssertEqual("CASE", defaults.CaseKeyword, "default case keyword");
        AssertEqual("DEFAULT", defaults.DefaultKeyword, "default branch keyword");
        AssertEqual("ENDSWITCH", defaults.EndSwitchKeyword, "default end-switch keyword");
        AssertSequence(["SVSPOTMOV"], defaults.CountInstructions);
        AssertSequence(["'", "COMM"], defaults.CommentPrefixes);
        AssertTrue(defaults.IsCommentLine("' CALL JOB:HIDDEN"), "apostrophe is a default comment prefix");
        AssertTrue(defaults.IsCommentLine("COMM CALL JOB:HIDDEN"), "COMM is a default comment prefix");
        AssertTrue(!defaults.IsCommentLine("COMMENTED"), "COMM requires a word boundary");
        AssertTrue(!StaticAnalysisRules.IsValidKeyword("SV SPOT"), "keyword cannot contain whitespace");

        // More count instructions and different comment prefixes apply line by line.
        string countFile = Path.Combine(scope.Path, "COUNT.JBI");
        File.WriteAllText(countFile, string.Join("\r\n",
        [
            "NOP",
            "SVSPOTMOV",
            "SPOT_A 100",
            "SPOT_B EXTRA",
            "SPOT_AX",
            "// SPOT_A",
            "; SPOT_B",
            "COMM SPOT_A",
            "' SPOT_A",
            "CALL JOB:CHILD",
            "// CALL JOB:COMMENTED",
            "COMM CALL JOB:DISABLED",
            "; CALL JOB:SEMI_ACTIVE"
        ]), Encoding.ASCII);
        var customCountRules = new StaticAnalysisRules
        {
            CountInstructions = ["SVSPOTMOV", "SPOT_A", "spot_b"],
            CommentPrefixes = ["'", "COMM", "//"]
        };
        ParsedJbi customCounts = JbiParser.Parse(countFile, customCountRules);
        AssertEqual(3, customCounts.SpotCount,
            "SVSPOTMOV plus two added instructions count; SPOT_AX, disabled and different-prefix lines do not");
        AssertSequence(["CHILD.JBI", "SEMI_ACTIVE.JBI"], customCounts.Calls.Select(c => c.JobName).ToArray());
        AssertEqual(1, JbiParser.Parse(countFile).SpotCount, "default rules still count only SVSPOTMOV");

        // All five control-flow roles are configurable for other controller dialects.
        string dialectFile = Path.Combine(scope.Path, "DIALECT.JBI");
        File.WriteAllText(dialectFile, string.Join("\r\n",
        [
            "SELECT I001",
            "  WHEN 7",
            "    DO JOB:CHILD",
            "  OTHERWISE",
            "    DO JOB:OTHER",
            "ENDSELECT",
            "SPOT_X"
        ]), Encoding.ASCII);
        var dialectRules = new StaticAnalysisRules
        {
            CallKeyword = "DO",
            SwitchKeyword = "SELECT",
            CaseKeyword = "WHEN",
            DefaultKeyword = "OTHERWISE",
            EndSwitchKeyword = "ENDSELECT",
            CountInstructions = ["SPOT_X"]
        };
        ParsedJbi dialect = JbiParser.Parse(dialectFile, dialectRules);
        AssertEqual(1, dialect.SpotCount, "renamed count instruction is recognized");
        AssertEqual(2, dialect.Calls.Count, "renamed call keyword is recognized");
        AssertEqual("CHILD.JBI", dialect.Calls[0].JobName, "renamed call target");
        AssertEqual("I001=7", string.Join(";", dialect.Calls[0].Decisions), "renamed switch/case decision");
        AssertEqual("OTHER.JBI", dialect.Calls[1].JobName, "renamed default branch call");
        AssertEqual(0, dialect.Calls[1].Decisions.Count, "renamed default clears the CASE value");

        // The main-program catalogue must use the same configured keywords as the tracer.
        string dialectRoot = Path.Combine(scope.Path, "Robot", "WX20_R01");
        Directory.CreateDirectory(dialectRoot);
        File.WriteAllText(Path.Combine(dialectRoot, "MAIN.JBI"),
            string.Join("\r\n",
            [
                "SELECT I001",
                "  WHEN 7",
                "    DO JOB:P07_DIALECT",
                "ENDSELECT"
            ]), Encoding.ASCII);
        File.WriteAllText(Path.Combine(dialectRoot, "P07_DIALECT.JBI"), "NOP\r\n", Encoding.ASCII);
        ProjectAnalysis dialectAnalysis = new ProjectAnalyzer().Analyze(
            dialectRoot, rulesSelector: _ => dialectRules);
        AssertSequence(["7"], dialectAnalysis.ModelCatalog.Select(c => c.MainCase).ToArray());
        AssertEqual(0, new ProjectAnalyzer().Analyze(dialectRoot).ModelCatalog.Count,
            "default keywords do not discover the renamed dialect");

        // Normalization is defensive: invalid tokens fall back, duplicates collapse.
        StaticAnalysisRules normalized = new StaticAnalysisRules
        {
            CallKeyword = " call ",
            SwitchKeyword = "not valid",
            CountInstructions = [" spot_a ", "SPOT_A", "bad value"],
            CommentPrefixes = ["//", "//", "   "]
        }.CloneNormalized();
        AssertEqual("CALL", normalized.CallKeyword, "keyword normalized to uppercase");
        AssertEqual("SWITCH", normalized.SwitchKeyword, "invalid keyword falls back to default");
        AssertSequence(["SPOT_A"], normalized.CountInstructions);
        AssertSequence(["//"], normalized.CommentPrefixes);

        // End-to-end: the analyzer consumes the configured rules, and CheckService reloads the
        // per-project rule set from state before the next run.
        string projectRoot = Path.Combine(scope.Path, "Robot", "WX10_R01");
        Directory.CreateDirectory(projectRoot);
        File.WriteAllText(Path.Combine(projectRoot, "MAIN.JBI"),
            "NOP\r\nCALL JOB:WRAP\r\n", Encoding.ASCII);
        File.WriteAllText(Path.Combine(projectRoot, "WRAP.JBI"),
            "NOP\r\nSVSPOTMOV\r\nSPOT_A\r\nSPOT_B\r\nSPOT_A\r\n// CALL JOB:NOT_FOLLOWED\r\n",
            Encoding.ASCII);
        StaticAnalysisRules persistedRules = new()
        {
            CountInstructions = ["SPOT_A", "SPOT_B"],
            CommentPrefixes = ["'", "COMM", "//"]
        };
        ProjectAnalysis customAnalysis = new ProjectAnalyzer().Analyze(
            projectRoot, rulesSelector: _ => persistedRules);
        RawCheckRow customRow = customAnalysis.AllRows.Single();
        AssertEqual(3, customRow.SpotCount, "analyzer uses the added count instructions");
        AssertTrue(customAnalysis.Diagnostics.All(d => d.Code != "MissingJob"),
            "analyzer honors the added comment prefix and does not follow // CALL");
        AssertEqual(1, new ProjectAnalyzer().Analyze(projectRoot).AllRows.Single().SpotCount,
            "default analyzer behavior is unchanged");

        string output = Path.Combine(scope.Path, "out");
        string statePath = Path.Combine(scope.Path, "state.json");
        var options = new CheckOptions { OutputDirectory = output, StatePath = statePath, LineName = "WX10" };
        var setup = new CheckService(() => Offset(2026, 12, 21, 11, 0, 0));
        CheckOutcome baseline = setup.Run(projectRoot, options);
        AssertEqual(1, baseline.PreviewRows.Single().Count, "default rule run uses SVSPOTMOV");
        var store = new LedgerStore(statePath);
        LedgerState state = store.Load();
        ProjectLedger project = state.Projects.Single();
        AssertSequence(["SVSPOTMOV"], project.Scope.AnalysisRules.CountInstructions);
        project.Scope.AnalysisRules = persistedRules;
        AssertSequence(["1"], project.Models.Single().Configs.Select(c => c.RawKey).ToArray());
        AssertTrue(project.Scope.ConfigsManual == false, "default Config auto-fill stays automatic");
        store.Save(state);

        var signals = new List<WorkflowSignal>();
        CheckOutcome outcome = new CheckService(() => Offset(2026, 12, 21, 11, 1, 0)).Run(
            projectRoot, options, workflow: new InlineProgress<WorkflowSignal>(signals.Add));
        AssertEqual(1, outcome.PreviewRows.Count, "custom rules still form one check row");
        AssertEqual(3, outcome.PreviewRows[0].Count, "persisted custom count instructions drive the next run");
        string parseDetail = signals.First(s => s.StepId == WorkflowStepIds.ParseMain).Detail ?? "";
        AssertTrue(parseDetail.Contains("SPOT_A", StringComparison.Ordinal) &&
                   parseDetail.Contains("SPOT_B", StringComparison.Ordinal) &&
                   parseDetail.Contains("//", StringComparison.Ordinal),
            "workflow detail reports the active count instructions and comment prefixes");
        string audit = File.ReadAllText(outcome.AuditPath);
        AssertTrue(audit.Contains("\"计数指令\"", StringComparison.Ordinal) &&
                   audit.Contains("SPOT_A", StringComparison.Ordinal) &&
                   audit.Contains("\"注释或禁用前缀\"", StringComparison.Ordinal) &&
                   audit.Contains("\"//\"", StringComparison.Ordinal),
            "audit records the applied static-analysis rules");
        ProjectScopeSettings savedScope = store.Load().Projects.Single().Scope;
        AssertSequence(["SPOT_A", "SPOT_B"], savedScope.AnalysisRules.CountInstructions);
        AssertSequence(["'", "COMM", "//"], savedScope.AnalysisRules.CommentPrefixes);

        // v5 ledgers have no rules property; migration must keep the project and supply defaults.
        string legacyPath = Path.Combine(scope.Path, "legacy-v5.json");
        var legacyStore = new LedgerStore(legacyPath);
        LedgerState legacy = new() { SchemaVersion = 5 };
        legacy.Projects.Add(new ProjectLedger { LineName = "LEGACY" });
        legacyStore.Save(legacy);
        LedgerState upgraded = legacyStore.Load();
        AssertEqual(LedgerState.CurrentSchemaVersion, upgraded.SchemaVersion, "v5 ledger migrates to current schema");
        AssertEqual("LEGACY", upgraded.Projects.Single().LineName, "v5 project is retained");
        AssertSequence(["SVSPOTMOV"], upgraded.Projects.Single().Scope.AnalysisRules.CountInstructions);
        AssertSequence(["'", "COMM"], upgraded.Projects.Single().Scope.AnalysisRules.CommentPrefixes);
    }

    private static void TestZipAndInvalidInput()
    {
        using var scope = new TempScope("zip");
        string project = CreateSyntheticProject(scope.Path, ("FE020_R01", false));
        string zipPath = Path.Combine(scope.Path, "robot-project.zip");
        ZipFile.CreateFromDirectory(project, zipPath, CompressionLevel.Fastest, includeBaseDirectory: true);
        string output = Path.Combine(scope.Path, "out");
        string zipState = Path.Combine(scope.Path, "zip-state.json");
        PrepareAllConfigs(project, zipState, output);
        var outcome = new CheckService(() => Offset(2026, 12, 19, 11, 0, 0)).Run(
            zipPath, new CheckOptions { OutputDirectory = output, StatePath = zipState });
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

    /// <summary>
    /// Kept as a no-op call site for the older tests: v7 automatically fills every observed
    /// Config on the first run when the engineer has not explicitly maintained the list.
    /// </summary>
    private static void PrepareAllConfigs(
        string projectPath, string statePath, string outputDirectory, string? lineName = null)
    {
        // Intentionally empty: automatic scope filling replaces the former test fixture setup.
        _ = projectPath;
        _ = statePath;
        _ = outputDirectory;
        _ = lineName;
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

    private static void TestLegacyWorkbookRepair()
    {
        using var scope = new TempScope("legacy-repair");
        string project = CreateSyntheticProject(scope.Path, ("FE020_R01", false));
        string output = Path.Combine(scope.Path, "out");
        string state = Path.Combine(scope.Path, "state.json");
        PrepareAllConfigs(project, state, output);
        CheckOutcome outcome = new CheckService(() => Offset(2026, 12, 22, 9, 0, 0)).Run(
            project, new CheckOptions { OutputDirectory = output, StatePath = state });
        AssertOnlyDataRangeLocked(XlsxReader.Read(outcome.WorkbookPath).FindSheet("FE020")!, "A4:D19", "E5");

        // Rewrite the package into the v1.8.1/v1.8.2 shape: allow-edit range over the
        // data block, everything else locked. Opening it through the repair path must
        // invert that so the data cells are protected and the rest editable.
        string workbook = outcome.WorkbookPath;
        string legacyDir = Path.Combine(scope.Path, "legacy");
        Directory.CreateDirectory(legacyDir);
        string legacy = Path.Combine(legacyDir, Path.GetFileName(workbook));
        RewriteToLegacyProtection(workbook, legacy);

        XlsxSheet legacySheet = XlsxReader.Read(legacy).FindSheet("FE020")!;
        AssertTrue(legacySheet.EditableRanges.Count > 0, "legacy file carries an allow-edit range");
        AssertTrue(legacySheet.DefaultCellLocked, "legacy file locks the default style");

        AssertTrue(LegacyWorkbookRepair.TryRepair(legacy, outcome.AuditPath), "legacy workbook repaired");
        XlsxSnapshot repaired = XlsxReader.Read(legacy);
        AssertOnlyDataRangeLocked(repaired.FindSheet("FE020")!, "A4:D19", "E5");
        AssertEqual("11", repaired.FindSheet("FE020")!.Get("D4"), "repaired data preserved");
        AssertEqual(WorkbookDocument.FooterTextFor("A4:D19"), repaired.FindSheet("FE020")!.Get("A21"),
            "repaired footer describes the locked data range");
        AssertTrue(!LegacyWorkbookRepair.TryRepair(legacy, outcome.AuditPath),
            "already-repaired workbook is not rewritten again");
    }

    private static void RewriteToLegacyProtection(string source, string destination)
    {
        using ZipArchive input = ZipFile.OpenRead(source);
        using ZipArchive output = ZipFile.Open(destination, ZipArchiveMode.Create);
        foreach (ZipArchiveEntry entry in input.Entries)
        {
            if (!entry.FullName.StartsWith("xl/worksheets/sheet", StringComparison.Ordinal) &&
                entry.FullName != "xl/styles.xml")
            {
                ZipArchiveEntry copy = output.CreateEntry(entry.FullName, CompressionLevel.Optimal);
                using (Stream from = entry.Open())
                using (Stream to = copy.Open()) from.CopyTo(to);
                continue;
            }
            string xml;
            using (StreamReader reader = new(entry.Open())) xml = reader.ReadToEnd();
            xml = xml.Replace("locked=\"0\"", "locked=\"1\"", StringComparison.Ordinal);
            if (entry.FullName != "xl/styles.xml")
            {
                xml = xml.Replace("formatCells=\"1\" formatColumns=\"1\" formatRows=\"1\" insertRows=\"1\" insertColumns=\"1\" insertHyperlinks=\"1\" deleteColumns=\"1\" deleteRows=\"1\" sort=\"1\" autoFilter=\"1\" pivotTables=\"1\"",
                    "formatCells=\"0\" formatColumns=\"0\" formatRows=\"0\" insertRows=\"0\" insertColumns=\"0\" insertHyperlinks=\"0\" deleteColumns=\"0\" deleteRows=\"0\" sort=\"0\" autoFilter=\"0\" pivotTables=\"0\"",
                    StringComparison.Ordinal);
                xml = xml.Replace("<mergeCells", "<protectedRanges><protectedRange sqref=\"A4:D19\" name=\"Range1\"/></protectedRanges><mergeCells",
                    StringComparison.Ordinal);
                xml = xml.Replace("不可编辑，其余单元格可编辑", "可编辑，其余单元格不可编辑", StringComparison.Ordinal);
            }
            ZipArchiveEntry legacyEntry = output.CreateEntry(entry.FullName, CompressionLevel.Optimal);
            using StreamWriter writer = new(legacyEntry.Open(), new UTF8Encoding(false));
            writer.Write(xml);
        }
    }

    /// <summary>
    /// Portable factory workspace: one directory owns ledger, workflow, outputs and logs.
    /// Moving the directory keeps every recorded path valid, and a legacy machine-wide ledger
    /// can be copied into a fresh workspace without touching the source files.
    /// </summary>
    private static void TestFactoryWorkspace()
    {
        using var scope = new TempScope("factory-workspace");
        string factory = Path.Combine(scope.Path, "安庆工厂");
        FactoryWorkspace workspace = FactoryWorkspace.OpenOrCreate(factory);
        AssertTrue(Directory.Exists(workspace.OutputDirectory), "workspace creates output folder");
        AssertTrue(Directory.Exists(workspace.LogsDirectory), "workspace creates logs folder");
        AssertTrue(File.Exists(workspace.MarkerPath), "workspace writes factory marker");

        string? remembered = null;
        var locator = new WorkspaceLocator(Path.Combine(scope.Path, "pointer", "workspace.json"));
        locator.Remember(workspace);
        remembered = locator.Load();
        AssertEqual(workspace.RootPath, remembered!, "last factory directory is remembered");
        AssertTrue(new WorkspaceLocator(Path.Combine(scope.Path, "missing.json")).Load() is null,
            "missing pointer yields no remembered workspace");

        string project = CreateSyntheticProject(scope.Path, ("FE020_R01", false));
        var options = new CheckOptions
        {
            OutputDirectory = workspace.OutputDirectory,
            StatePath = workspace.StatePath,
            DataDirectory = workspace.RootPath,
            LineName = "安庆UB"
        };
        CheckOutcome outcome = new CheckService(() => Offset(2026, 12, 22, 15, 0, 0)).Run(project, options);
        AssertTrue(outcome.WorkbookPath.StartsWith(workspace.OutputDirectory, StringComparison.OrdinalIgnoreCase),
            "workbook lands inside the factory directory");
        AssertTrue(outcome.AuditPath.StartsWith(workspace.OutputDirectory, StringComparison.OrdinalIgnoreCase),
            "audit json lands inside the factory directory");
        AssertTrue(File.Exists(workspace.StatePath), "ledger state lives in the factory directory");

        // Simulate hand-over: rename the whole factory directory, then reload it through the
        // new root. Every recorded path must point at the moved files, not the old location.
        string moved = Path.Combine(scope.Path, "交给后来人的工厂");
        Directory.Move(workspace.RootPath, moved);
        var movedStore = new LedgerStore(Path.Combine(moved, "state.json"), moved);
        LedgerState reloaded = movedStore.Load();
        ProjectLedger projectLedger = reloaded.Projects.Single();
        RunLedger run = projectLedger.Runs.Single();
        AssertEqual(moved, reloaded.DataDirectory, "data directory is rebound to the new root");
        AssertTrue(run.OutputPath.StartsWith(Path.Combine(moved, "核对结果"), StringComparison.OrdinalIgnoreCase),
            "historical workbook path rebases after the directory move");
        AssertTrue(File.Exists(run.OutputPath), "rebased workbook actually exists");
        AssertTrue(!run.OutputPath.Contains("安庆工厂", StringComparison.OrdinalIgnoreCase),
            "old workspace root is no longer referenced");

        // Legacy machine-wide ledger migration copies history into a new factory directory
        // while leaving the legacy files untouched.
        string legacyRoot = Path.Combine(scope.Path, "legacy");
        Directory.CreateDirectory(legacyRoot);
        string legacyState = Path.Combine(legacyRoot, "state.json");
        string legacyWorkflow = Path.Combine(legacyRoot, "workflow.json");
        var legacyStore = new LedgerStore(legacyState);
        legacyStore.Save(new LedgerState { OutputDirectory = Path.Combine(legacyRoot, "out") });
        File.WriteAllText(legacyWorkflow, "{\"schemaVersion\":2}");
        string targetFactory = Path.Combine(scope.Path, "新工厂目录");
        var target = FactoryWorkspace.ForRoot(targetFactory);
        AssertTrue(FactoryWorkspaceMigration.MigrateFromLegacy(
                target, legacyState, legacyWorkflow, Offset(2026, 12, 22, 15, 0, 0)),
            "legacy ledger is migrated into the factory directory");
        AssertTrue(File.Exists(target.StatePath), "migrated factory ledger exists");
        AssertTrue(File.Exists(target.WorkflowPath), "migrated workflow exists");
        AssertTrue(File.Exists(legacyState), "legacy ledger is left untouched for rollback");
        AssertTrue(!FactoryWorkspaceMigration.MigrateFromLegacy(
                target, legacyState, legacyWorkflow, Offset(2026, 12, 22, 15, 0, 0)),
            "migration never overwrites an existing factory ledger");
    }

    private static void TestRenameMigration()
    {
        using var temp = new TempScope("rename-migration");
        string statePath = Path.Combine(temp.Path, "state.json");
        var store = new LedgerStore(statePath);
        string oldDefault = CheckService.LegacyDefaultOutputDirectory;
        string newDefault = CheckService.DefaultOutputDirectory;
        AssertTrue(oldDefault.EndsWith(Path.Combine("焊点清点台", "核对结果"), StringComparison.Ordinal),
            "legacy default keeps the old product folder");
        AssertTrue(newDefault.EndsWith(Path.Combine(AppInfo.ProductName, "核对结果"), StringComparison.Ordinal),
            "new default uses the renamed product folder");

        string historyPath = Path.Combine(oldDefault, "历史核对表.xlsx");
        store.Save(new LedgerState { OutputDirectory = oldDefault, LastWorkbookPath = historyPath });
        LedgerState migrated = store.Load();
        AssertEqual(newDefault, migrated.OutputDirectory, "legacy default output directory migrated");
        AssertEqual(historyPath, migrated.LastWorkbookPath, "historical workbook path is not rewritten");

        string custom = Path.Combine(temp.Path, "现场自定义输出");
        store.Save(new LedgerState { OutputDirectory = custom });
        AssertEqual(custom, store.Load().OutputDirectory, "custom output directory is preserved");
    }

    private static void AssertOnlyDataRangeLocked(XlsxSheet sheet, string dataRange, string unlockedReference)
    {
        AssertTrue(sheet.IsProtected, $"{sheet.Name}: worksheet protection enabled");
        AssertEqual(0, sheet.EditableRanges.Count, $"{sheet.Name}: no Allow Edit Range may bypass cell protection");
        AssertTrue(!sheet.DefaultCellLocked, $"{sheet.Name}: unused cells use the unlocked default style");
        string[] corners = dataRange.Split(':');
        (int startCol, int startRow) = ParseCellReference(corners[0]);
        (int endCol, int endRow) = ParseCellReference(corners[1]);
        int lockedInRange = 0;
        foreach ((string reference, bool locked) in sheet.CellLockStates)
        {
            (int col, int row) = ParseCellReference(reference);
            bool inside = col >= startCol && col <= endCol && row >= startRow && row <= endRow;
            AssertEqual(inside, locked, $"{sheet.Name}!{reference} locked state");
            if (inside) lockedInRange++;
        }
        int expectedCells = (endCol - startCol + 1) * (endRow - startRow + 1);
        AssertEqual(expectedCells, lockedInRange, $"{sheet.Name}: every data-range cell is explicitly locked");
        AssertTrue(sheet.IsCellLocked(corners[0]), $"{sheet.Name}: first data cell locked");
        AssertTrue(!sheet.IsCellLocked(unlockedReference), $"{sheet.Name}: unused cell outside data range unlocked");
        AssertTrue(!sheet.IsCellLocked("A1"), $"{sheet.Name}: header cell unlocked");
        int footerRow = sheet.Cells.Keys
            .Select(reference => ParseCellReference(reference).Row)
            .Max();
        AssertTrue(!sheet.IsCellLocked($"A{footerRow}"), $"{sheet.Name}: footer cell unlocked");
    }

    private static (int Column, int Row) ParseCellReference(string reference)
    {
        int index = 0;
        int column = 0;
        while (index < reference.Length && char.IsLetter(reference[index]))
        {
            column = column * 26 + (char.ToUpperInvariant(reference[index]) - 'A' + 1);
            index++;
        }
        return (column, int.Parse(reference[index..], CultureInfo.InvariantCulture));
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
